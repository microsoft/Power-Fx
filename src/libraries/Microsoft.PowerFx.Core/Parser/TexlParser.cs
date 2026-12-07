// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml.Linq;
using Microsoft.PowerFx.Core.Errors;
using Microsoft.PowerFx.Core.IR;
using Microsoft.PowerFx.Core.Localization;
using Microsoft.PowerFx.Core.Types;
using Microsoft.PowerFx.Core.Utils;
using Microsoft.PowerFx.Syntax;
using Microsoft.PowerFx.Syntax.SourceInformation;

namespace Microsoft.PowerFx.Core.Parser
{
    internal sealed class TexlParser
    {
        [Flags]
        public enum Flags
        {
            None = 0,

            // When specified, expression chaining is allowed (e.g. in the context of behavior rules).
            EnableExpressionChaining = 1 << 0,

            // When specified, this is a named formula to be parsed. Mutually exclusive to EnableExpressionChaining.
            NamedFormulas = 1 << 1,

            // When specified, literal numbers are treated as floats.  By default, literal numbers are decimals.
            NumberIsFloat = 1 << 2,

            // When specified, allows reserved keywords to be used as identifiers.
            DisableReservedKeywords = 1 << 3,

            // Text first.  Implemented entirely in the Lexer.
            TextFirst = 1 << 5,

            // Parse supports Attributes on Named Formulas/Udfs.
            AllowAttributes = 1 << 6,

            // Apart from PA, should always be included.
            PFxV1 = 1 << 7,
        }

        private bool _hasSemicolon = false;

        // This is used in NamedFormula mode to record startindex of named formula identifier token.
        private int _startingIndex = 0;

        private readonly TokenCursor _curs;
        private readonly Stack<Flags> _flagsMode;
        private List<TexlError> _errors;

        // Nodes are assigned an integer id that is used to index into arrays later.
        private int _idNext;

        // Track the parsing depth and enforce a maximum, to avoid excessive recursion.
        private int _depth;
        private const int MaxAllowedExpressionDepth = 50;

        private readonly List<CommentToken> _comments = new List<CommentToken>();
        private SourceList _before;
        private SourceList _after;
        private readonly Features _features;

        // Represents temporary extra trivia, for when a parsing method
        // had to parse tailing trivia to do 1-lookahead. Will be
        // collected by the next call to ParseTrivia.
        private ITexlSource _extraTrivia;

        private TexlParser(IReadOnlyList<Token> tokens, Flags flags, Features features = null)
        {
            Contracts.AssertValue(tokens);

            features ??= Features.None;
            _depth = 0;
            _curs = new TokenCursor(tokens);
            _flagsMode = new Stack<Flags>();
            _flagsMode.Push(flags);
            _features = features;
        }

        /// <summary>
        /// Parses a script with both named formulas, user defined functions and user defined types.
        /// </summary>
        /// <param name="script">Script to be parsed.</param>
        /// <param name="parserOptions">Options for parsing an expression.</param>
        /// <param name="features">Power Fx feature flags.</param>
        /// <returns><see cref="ParseUserDefinitionResult"/>.</returns>
        public static ParseUserDefinitionResult ParseUserDefinitionScript(string script, ParserOptions parserOptions, Features features = null)
        {
            Contracts.AssertValue(parserOptions);
            var flags = Flags.NamedFormulas |
                (parserOptions.NumberIsFloat ? Flags.NumberIsFloat : 0) |
                (parserOptions.AllowAttributes ? Flags.AllowAttributes : 0);
            var formulaTokens = TokenizeScript(script, parserOptions.Culture, flags);
            var parser = new TexlParser(formulaTokens, flags, features);

            return parser.ParseUDFsAndNamedFormulas(script, parserOptions);
        }

        private bool ParseUDFArgs(out HashSet<UDFArg> args)
        {
            args = new HashSet<UDFArg>();
            int argIndex = 0;
            if (TokEat(TokKind.ParenOpen) == null)
            {
                return false;
            }

            ParseTrivia();
            while (_curs.TokCur.Kind != TokKind.ParenClose)
            {
                ParseTrivia();
                var varIdent = TokEat(TokKind.Ident);
                ParseTrivia();
                var colonToken = TokEat(TokKind.Colon, addError: false);
                if (colonToken == null)
                {
                    CreateError(_curs.TokCur, TexlStrings.ErrUDF_MissingParamType);

                    if (varIdent != null)
                    {
                        // Add incomplete UDFArgs (colon & type are missing) as well, these are needed for intellisense.
                        args.Add(new UDFArg(varIdent.As<IdentToken>(), typeIdent: null, colonToken: null, argIndex));
                    }

                    // If the result was an error, keep moving cursor until end of expression
                    MoveToNextUserDefinition();

                    return false;
                }

                ParseTrivia();

                var varType = TokEat(TokKind.Ident, addError: false);
                if (varType == null)
                {
                    CreateError(_curs.TokCur, TexlStrings.ErrUDF_MissingParamType);

                    if (varIdent != null)
                    {
                        // Add incomplete UDFArgs (type is mising) as well, these are needed for intellisense.
                        args.Add(new UDFArg(varIdent.As<IdentToken>(), typeIdent: null, colonToken, argIndex));
                    }

                    // If the result was an error, keep moving cursor until end of expression
                    MoveToNextUserDefinition();

                    return false;
                }

                if (varIdent == null)
                {
                    // If the result was an error, keep moving cursor until end of expression
                    MoveToNextUserDefinition();

                    return false;
                }

                ParseTrivia();

                args.Add(new UDFArg(varIdent.As<IdentToken>(), varType.As<IdentToken>(), colonToken, argIndex++));
                if (_curs.TokCur.Kind != TokKind.ParenClose && _curs.TokCur.Kind != TokKind.Comma)
                {
                    ErrorTid(_curs.TokCur, TokKind.Comma);

                    // If the result was an error, keep moving cursor until end of expression
                    MoveToNextUserDefinition();

                    return false;
                }
                else if (_curs.TokCur.Kind == TokKind.Comma)
                {
                    TokEat(TokKind.Comma);
                }
            }

            ParseTrivia();

            TokEat(TokKind.ParenClose);
            return true;
        }

        private void MoveToNextUserDefinition()
        {
            // Move to semicolon
            while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
            {
                _curs.TokMove();
            }

            if (_curs.TidCur == TokKind.Semicolon)
            {
                // Consume semicolon and any comments
                _curs.TokMove();
                ParseTrivia();
            }
        }

        private TypeLiteralNode ParseTypeLiteral(Identifier typeLiteralIdentifier)
        {
            var lefterTrivia = ParseTrivia();
            var parenOpen = TokEat(TokKind.ParenOpen);
            var leftTrivia = ParseTrivia();
            var sourceList = new List<ITexlSource>
            {
                new IdentifierSource(typeLiteralIdentifier),
                lefterTrivia,
                new TokenSource(parenOpen),
                leftTrivia
            };

            var expr = ParseExpr(Precedence.None);
            sourceList.Add(new NodeSource(expr));
            sourceList.Add(ParseTrivia());

            var parenClose = TokEat(TokKind.ParenClose);

            if (parenClose != null)
            {
                sourceList.Add(new TokenSource(parenClose));
            }

            return new TypeLiteralNode(ref _idNext, parenOpen, expr, new SourceList(sourceList));
        }

        private IReadOnlyList<Attribute> MaybeParseAttributes(List<Attribute> incompleteAttributes)
        {
            var attributes = new List<Attribute>();

            while (_curs.TidCur == TokKind.BracketOpen)
            {
                var openBracket = _curs.TokCur;
                _curs.TokMove();
                ParseTrivia();

                var annotationName = TokEat(TokKind.Ident);
                if (annotationName == null)
                {
                    CreateError(_curs.TokCur, TexlStrings.ErrNamedFormula_MissingValue);
                    _curs.TokMove();
                    break;
                }

                ParseTrivia();

                var argumentTokens = new List<Token>();
                Token openParen = null;
                Token closeParen = null;

                if (_curs.TidCur == TokKind.ParenOpen)
                {
                    openParen = _curs.TokCur;
                    _curs.TokMove();
                    ParseTrivia();

                    while (_curs.TidCur == TokKind.StrLit || _curs.TidCur == TokKind.Ident)
                    {
                        argumentTokens.Add(_curs.TokCur);
                        _curs.TokMove();
                        ParseTrivia();

                        if (_curs.TidCur == TokKind.Comma)
                        {
                            _curs.TokMove();
                            ParseTrivia();
                            if (!CanConsumeAttributeArgumentAfterComma())
                            {
                                break;
                            }
                        }
                        else
                        {
                            break;
                        }
                    }

                    closeParen = TokEat(TokKind.ParenClose);
                    ParseTrivia();
                }

                var closeBracket = TokEat(TokKind.BracketClose);
                ParseTrivia();

                var attribute = new Attribute(annotationName.As<IdentToken>(), argumentTokens, openBracket, openParen, closeParen, closeBracket);
                attributes.Add(attribute);

                if (closeBracket == null)
                {
                    PreserveIncompleteAttributes(attributes, incompleteAttributes);
                    attributes.Clear();
                    break;
                }
            }

            return attributes;
        }

        private bool CanConsumeAttributeArgumentAfterComma()
        {
            if (_curs.TidCur != TokKind.StrLit && _curs.TidCur != TokKind.Ident)
            {
                return false;
            }

            var nextToken = _curs.TidPeek(PeekSkipTrivia(1));
            return nextToken == TokKind.Comma ||
                nextToken == TokKind.ParenClose;
        }

        private static void PreserveIncompleteAttributes(IReadOnlyList<Attribute> attributes, List<Attribute> incompleteAttributes)
        {
            if (attributes != null && attributes.Count > 0)
            {
                incompleteAttributes.AddRange(attributes);
            }
        }

        private ParseUserDefinitionResult ParseUDFsAndNamedFormulas(string script, ParserOptions parserOptions)
        {
            var udfs = new List<UDF>();
            var namedFormulas = new List<NamedFormula>();
            var definedTypes = new List<DefinedType>();
            var definitionsLikely = false;

            var userDefinitionSourceInfos = new List<UserDefinitionSourceInfo>();
            var definitionBeforeTrivia = new List<ITexlSource>();
            var declarationStart = 0;
            var index = 0;

            // Attributes that were parsed but never attached to a definition because the
            // attribute group is incomplete, or no UDF or named-formula name followed them.
            // Preserving them lets IntelliSense offer attribute/argument suggestions even
            // though the statement is not yet a complete definition.
            var incompleteAttributes = new List<Attribute>();

            // Trivia after the last terminating semicolon; captured so FormatUserDefinitions
            // can emit trailing comments (issue #2997). Overwritten on each iteration so only
            // the final post-semicolon ParseTrivia survives — by construction that is the
            // trivia between the last ";" and EOF.
            ITexlSource trailingTrivia = null;

            ParseTrivia();

            while (_curs.TokCur.Kind != TokKind.Eof)
            {
                IReadOnlyList<Attribute> attributes = null;
                if (_flagsMode.Peek().HasFlag(Flags.AllowAttributes))
                {
                    attributes = MaybeParseAttributes(incompleteAttributes);
                }

                var thisIdentifier = TokEat(TokKind.Ident);
                if (thisIdentifier == null)
                {
                    PreserveIncompleteAttributes(attributes, incompleteAttributes);
                    CreateError(_curs.TokCur, TexlStrings.ErrNamedFormula_MissingValue);
                    _curs.TokMove();
                    continue;
                }

                ParseTrivia();
                _startingIndex = thisIdentifier.Span.Min;

                if (_curs.TidCur == TokKind.Semicolon)
                {
                    PreserveIncompleteAttributes(attributes, incompleteAttributes);
                    CreateError(thisIdentifier, TexlStrings.ErrNamedFormula_MissingValue);
                    _curs.TokMove();
                    continue;
                }

                if (_curs.TidCur == TokKind.ColonEqual)
                {
                    var declaration = script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart);
                    _curs.TokMove();
                    definitionBeforeTrivia.Add(ParseTrivia());
                    definitionsLikely = true;

                    if (_curs.TidCur == TokKind.Semicolon || _curs.TidCur == TokKind.Eof)
                    {
                        PreserveIncompleteAttributes(attributes, incompleteAttributes);
                        CreateError(thisIdentifier, TexlStrings.ErrNamedType_MissingTypeExpression);
                    }

                    // Extract expression
                    while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
                    {
                        // Parse expression
                        definitionBeforeTrivia.Add(ParseTrivia());
                        var result = ParseExpr(Precedence.None);

                        if (result is TypeLiteralNode typeLiteralNode && _features.IsUserDefinedTypesEnabled)
                        {
                            definedTypes.Add(new DefinedType(thisIdentifier.As<IdentToken>(), typeLiteralNode, typeLiteralNode.IsValid(out var _)));
                            userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.DefinedType, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));

                            declarationStart = _curs.TokCur.Span.Lim;
                            definitionBeforeTrivia = new List<ITexlSource>();
                            continue;
                        }
                        else
                        {
                            namedFormulas.Add(new NamedFormula(thisIdentifier.As<IdentToken>(), new Formula(result.GetCompleteSpan().GetFragment(script), result), _startingIndex, colonEqual: true, attributes));
                            userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.NamedFormula, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                            definitionBeforeTrivia = new List<ITexlSource>();
                        }

                        // If the result was an error, keep moving cursor until end of named type expression
                        if (result.Kind == NodeKind.Error)
                        {
                            while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
                            {
                                _curs.TokMove();
                            }
                        }
                    }

                    declarationStart = _curs.TokCur.Span.Lim;
                    _curs.TokMove();
                    trailingTrivia = ParseTrivia();
                }
                else if (_curs.TidCur == TokKind.Equ)
                {
                    var equalToken = _curs.TokCur;

                    var declaration = script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart);
                    _curs.TokMove();
                    definitionBeforeTrivia.Add(ParseTrivia());

                    if (_curs.TidCur == TokKind.Semicolon || _curs.TidCur == TokKind.Eof)
                    {
                        PreserveIncompleteAttributes(attributes, incompleteAttributes);
                        CreateError(thisIdentifier, TexlStrings.ErrNamedFormula_MissingValue);
                    }

                    // Extract expression
                    while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
                    {
                        // Parse expression
                        definitionBeforeTrivia.Add(ParseTrivia());
                        var result = ParseExpr(Precedence.None);

                        if (result is TypeLiteralNode _)
                        {
                            CreateError(equalToken, TexlStrings.ErrUserDefinedTypeIncorrectSyntax);
                            continue;
                        }

                        if (!parserOptions.AllowEqualOnlyNamedFormulas)
                        {
                            CreateError(equalToken, TexlStrings.ErrNamedFormulaColonEqualRequired);
                            continue;
                        }

                        definitionsLikely = true;

                        namedFormulas.Add(new NamedFormula(thisIdentifier.As<IdentToken>(), new Formula(result.GetCompleteSpan().GetFragment(script), result), _startingIndex, colonEqual: false, attributes));
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.NamedFormula, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        definitionBeforeTrivia = new List<ITexlSource>();

                        // If the result was an error, keep moving cursor until end of named formula expression
                        if (result.Kind == NodeKind.Error)
                        {
                            while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
                            {
                                _curs.TokMove();
                            }
                        }
                    }

                    declarationStart = _curs.TokCur.Span.Lim;
                    _curs.TokMove();
                    trailingTrivia = ParseTrivia();
                }
                else if (_curs.TidCur == TokKind.ParenOpen)
                {
                    if (!ParseUDFArgs(out HashSet<UDFArg> args))
                    {
                        udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken: null, returnType: null, new HashSet<UDFArg>(args), body: null, _hasSemicolon, parserOptions.NumberIsFloat, isValid: false, attributes));
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart), new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        declarationStart = _curs.TokCur.Span.Min;
                        definitionBeforeTrivia = new List<ITexlSource>();
                        continue;
                    }

                    ParseTrivia();

                    var colonToken = TokEat(TokKind.Colon, addError: false);
                    if (colonToken == null)
                    {
                        PreserveIncompleteAttributes(attributes, incompleteAttributes);
                        CreateError(_curs.TokCur, TexlStrings.ErrUDF_MissingReturnType);
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart), new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        _curs.TokMove();
                        declarationStart = _curs.TokCur.Span.Min;
                        definitionBeforeTrivia = new List<ITexlSource>();
                        continue;
                    }

                    ParseTrivia();
                    definitionsLikely = true;

                    var returnType = TokEat(TokKind.Ident, addError: false);
                    if (returnType == null)
                    {
                        CreateError(_curs.TokCur, TexlStrings.ErrUDF_MissingReturnType);
                        udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken, returnType: null, new HashSet<UDFArg>(args), body: null, _hasSemicolon, parserOptions.NumberIsFloat, isValid: false, attributes));

                        // Return type not found, move to next user definition
                        MoveToNextUserDefinition();

                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart), new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));

                        declarationStart = _curs.TokCur.Span.Min;
                        definitionBeforeTrivia = new List<ITexlSource>();
                        continue;
                    }

                    // <bracs-exp> ::= '{' (((<EXP> ';')+ <EXP>) | <EXP>) (';')? '}'

                    ParseTrivia();
                    if (_curs.TidCur == TokKind.CurlyOpen)
                    {
                        var declaration = script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart);

                        // Functions defined with a curly body will always be considered imperative, so mark this UDF if parser flag has been passed.
                        var isImperative = parserOptions.AllowsSideEffects;

                        _curs.TokMove();
                        _hasSemicolon = false;
                        definitionBeforeTrivia.Add(ParseTrivia());
                        _flagsMode.Push(parserOptions.AllowsSideEffects ? Flags.EnableExpressionChaining : Flags.None);

                        var errorCount = _errors?.Count;

                        var exp_result = ParseExpr(Precedence.None);
                        _flagsMode.Pop();
                        ParseTrivia();

                        if (TokEat(TokKind.CurlyClose) == null)
                        {
                            // Add incomplete UDF as they are needed for intellisense
                            udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken, returnType.As<IdentToken>(), new HashSet<UDFArg>(args), exp_result, isImperative: isImperative, parserOptions.NumberIsFloat, isValid: false, attributes));
                            userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                            break;
                        }

                        var bodyParseValid = _errors?.Count == errorCount;

                        udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken, returnType.As<IdentToken>(), new HashSet<UDFArg>(args), exp_result, isImperative: isImperative, parserOptions.NumberIsFloat, isValid: bodyParseValid, attributes));
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        definitionBeforeTrivia = new List<ITexlSource>();

                        declarationStart = _curs.TokCur.Span.Lim;
                    }
                    else if (_curs.TidCur == TokKind.Equ)
                    {
                        var declaration = script.Substring(declarationStart, _curs.TokCur.Span.Min - declarationStart);
                        _curs.TokMove();
                        definitionBeforeTrivia.Add(ParseTrivia());

                        var isImperative = _curs.TidCur == TokKind.CurlyOpen && parserOptions.AllowsSideEffects && !PeekIsRecord();

                        var errorCount = _errors?.Count;

                        var result = isImperative ? ParseUDFBody(ref definitionBeforeTrivia) : ParseExpr(Precedence.None);

                        var bodyParseValid = _errors?.Count == errorCount;

                        udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken, returnType.As<IdentToken>(), new HashSet<UDFArg>(args), result, isImperative: isImperative, parserOptions.NumberIsFloat, isValid: bodyParseValid, attributes));
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), declaration, new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        definitionBeforeTrivia = new List<ITexlSource>();

                        declarationStart = _curs.TokCur.Span.Lim;
                    }
                    else
                    {
                        CreateError(_curs.TokCur, TexlStrings.ErrUDF_MissingFunctionBody);
                        udfs.Add(new UDF(thisIdentifier.As<IdentToken>(), colonToken, returnType.As<IdentToken>(), new HashSet<UDFArg>(args), body: null, false, parserOptions.NumberIsFloat, isValid: false, attributes));
                        userDefinitionSourceInfos.Add(new UserDefinitionSourceInfo(index++, UserDefinitionType.UDF, thisIdentifier.As<IdentToken>(), script.Substring(declarationStart), new SourceList(definitionBeforeTrivia), GetExtraTriviaSourceList()));
                        break;
                    }

                    ParseTrivia();

                    if (_curs.TidCur == TokKind.Eof || TokEat(TokKind.Semicolon) == null)
                    {
                        // If we aren't at the end of the buffer (checked first),
                        // TokEat will check for a semicolon, and add an error (as a side effect) if it isn't found.
                        break;
                    }

                    trailingTrivia = ParseTrivia();
                }
                else
                {
                    // = or ( expected here
                    PreserveIncompleteAttributes(attributes, incompleteAttributes);
                    ErrorTid(_curs.TokCur, TokKind.Equ);
                    MoveToNextUserDefinition();
                }
            }

            return new ParseUserDefinitionResult(namedFormulas, udfs, definedTypes, _errors, _comments, userDefinitionSourceInfos: userDefinitionSourceInfos, definitionsLikely, trailingTrivia: trailingTrivia, incompleteAttributes: incompleteAttributes);
        }

        private SourceList GetExtraTriviaSourceList()
        {
            if (_extraTrivia == null)
            {
                return null;
            }

            // Transfer ownership of _extraTrivia into the returned SourceList. The original
            // caller (UserDefinitionSourceInfo.After) is now the authoritative holder of these
            // comment/whitespace tokens. Clearing here prevents the next post-semicolon
            // ParseTrivia() from re-consuming them as trailing trivia (issue #2997).
            // This matches prior effective semantics: previously the next ParseTrivia would
            // drain _extraTrivia and then discard the returned sources.
            var result = new SourceList(new List<ITexlSource> { _extraTrivia });
            _extraTrivia = null;
            return result;
        }

        // Look ahead to check if the upcoming token sequence is a record
        private bool PeekIsRecord()
        {
            if (_curs.TidCur != TokKind.CurlyOpen)
            {
                return false;
            }

            int lookAheadIdx = 1;

            lookAheadIdx = PeekSkipTrivia(lookAheadIdx);

            if (_curs.TidPeek(lookAheadIdx) == TokKind.CurlyClose)
            {
                return true;
            }

            if (_curs.TidPeek(lookAheadIdx++) != TokKind.Ident)
            {
                return false;
            }

            lookAheadIdx = PeekSkipTrivia(lookAheadIdx);

            if (_curs.TidPeek(lookAheadIdx) != TokKind.Colon)
            {
                return false;
            }

            return true;
        }

        // Return look-ahead index skipping any whitespace or comments
        private int PeekSkipTrivia(int startIdx)
        {
            int endOfTrivia = startIdx;
            while (_curs.TidPeek(endOfTrivia) == TokKind.Whitespace || _curs.TidPeek(endOfTrivia) == TokKind.Comment)
            {
                endOfTrivia++;
            }

            return endOfTrivia;
        }

        private TexlNode ParseUDFBody(ref List<ITexlSource> before)
        {
            // Temporarily store flags
            var flags = _flagsMode.Peek();
            if (_curs.TidCur == TokKind.CurlyOpen)
            {
                _curs.TokMove();
                before.Add(ParseTrivia());
                _flagsMode.Pop();
                _flagsMode.Push(flags | Flags.EnableExpressionChaining);
            }

            var result = ParseExpr(Precedence.None);
            ParseTrivia();

            // Restore flags
            _flagsMode.Pop();
            _flagsMode.Push(flags);

            // Expected curly close to terminate the UDF body
            TokEat(TokKind.CurlyClose);

            return result;
        }

        // Parse the script
        // Parsing strips out parens used to establish precedence, but these may be helpful to the
        // caller, so precedenceTokens provide a list of stripped tokens.
        internal static ParseResult ParseScript(string script, CultureInfo loc = null, Flags flags = Flags.None)
        {
            return ParseScript(script, Features.None, loc, flags);
        }

        internal static ParseResult ParseScript(string script, Features features, CultureInfo culture = null, Flags flags = Flags.None)
        {
            Contracts.AssertValue(script);
            Contracts.AssertValueOrNull(culture);

            var tokens = TokenizeScript(script, culture, flags);
            var parser = new TexlParser(tokens, flags, features);
            List<TexlError> errors = null;
            var parsetree = parser.Parse(ref errors);

            return new ParseResult(parsetree, errors, errors?.Any() ?? false, parser._comments, parser._before, parser._after, script, culture);
        }

        public static ParseFormulasResult ParseFormulasScript(string script, CultureInfo loc = null, Flags flags = Flags.None)
        {
            Contracts.AssertValue(script);
            Contracts.AssertValueOrNull(loc);

            return ParseFormulasScript(script, new ParserOptions() { Culture = loc }, flags);
        }

        public static ParseFormulasResult ParseFormulasScript(string script, ParserOptions parserOptions, Flags flags = Flags.None)
        {
            Contracts.AssertValue(script);
            Contracts.AssertValueOrNull(parserOptions);

            var formulaTokens = TokenizeScript(script, parserOptions?.Culture, flags | Flags.NamedFormulas);
            var parser = new TexlParser(formulaTokens, flags | Flags.NamedFormulas);

            return parser.ParseFormulas(script, parserOptions);
        }

        private ParseFormulasResult ParseFormulas(string script, ParserOptions parserOptions)
        {
            var namedFormulas = new List<KeyValuePair<IdentToken, TexlNode>>();
            ParseTrivia();

            if (parserOptions == null)
            {
                parserOptions = new ParserOptions();
            }

            while (_curs.TokCur.Kind != TokKind.Eof)
            {
                // Verify identifier
                var thisIdentifier = TokEat(TokKind.Ident);
                if (thisIdentifier != null)
                {
                    ParseTrivia();

                    // Verify "=" is allowed if used
                    if (_curs.TidCur == TokKind.Equ && !parserOptions.AllowEqualOnlyNamedFormulas)
                    {
                        CreateError(thisIdentifier, TexlStrings.ErrNamedFormulaColonEqualRequired);
                        _curs.TokMove();
                        continue;
                    }

                    // Verify "=" or ":="
                    if (_curs.TidCur == TokKind.Equ || _curs.TidCur == TokKind.ColonEqual)
                    {
                        _curs.TokMove();
                        ParseTrivia();

                        if (_curs.TidCur == TokKind.Semicolon)
                        {
                            CreateError(thisIdentifier, TexlStrings.ErrNamedFormula_MissingValue);
                        }

                        // Extract expression
                        while (_curs.TidCur != TokKind.Semicolon)
                        {
                            // Check if we're at EOF before a semicolon is found
                            if (_curs.TidCur == TokKind.Eof)
                            {
                                CreateError(_curs.TokCur, TexlStrings.ErrNamedFormula_MissingSemicolon);
                                return new ParseFormulasResult(namedFormulas, _errors);
                            }

                            // Parse expression
                            var result = ParseExpr(Precedence.None);

                            namedFormulas.Add(new KeyValuePair<IdentToken, TexlNode>(thisIdentifier.As<IdentToken>(), result));

                            // If the result was an error, keep moving cursor until end of named formula expression
                            if (result.Kind == NodeKind.Error)
                            {
                                while (_curs.TidCur != TokKind.Semicolon && _curs.TidCur != TokKind.Eof)
                                {
                                    _curs.TokMove();
                                }
                            }
                        }

                        _curs.TokMove();
                    }
                    else
                    {
                        _curs.TokMove();
                        continue;
                    }
                }
                else
                {
                    _curs.TokMove();
                    continue;
                }

                ParseTrivia();
            }

            return new ParseFormulasResult(namedFormulas, _errors);
        }

        private static IReadOnlyList<Token> TokenizeScript(string script, CultureInfo culture, Flags flags)
        {
            Contracts.AssertValue(script);
            Contracts.AssertValueOrNull(culture);
            var lexerFlags = (flags.HasFlag(Flags.NumberIsFloat) ? TexlLexer.Flags.NumberIsFloat : 0) |
                             (flags.HasFlag(Flags.DisableReservedKeywords) ? TexlLexer.Flags.DisableReservedKeywords : 0) |
                             (flags.HasFlag(Flags.TextFirst) ? TexlLexer.Flags.TextFirst : 0) |
                             (flags.HasFlag(Flags.PFxV1) ? TexlLexer.Flags.PFxV1 : 0);
            culture ??= CultureInfo.CurrentCulture; // $$$ can't use current culture

            return TexlLexer.GetLocalizedInstance(culture).LexSource(script, lexerFlags);
        }

        private TexlNode Parse(ref List<TexlError> errors)
        {
            Contracts.AssertValueOrNull(errors);

            _errors = errors;
            TexlNode node;
            var firstToken = _curs.TokCur;
            _before = new SourceList(ParseTrivia());

            if (_curs.TidCur == TokKind.Eof)
            {
                if (firstToken.Kind == TokKind.Comment && firstToken.As<CommentToken>().IsOpenBlock)
                {
                    // This provides an error message for when a block comment missing a closing '*/' is the only token in the formula bar
                    PostBlockCommentMissingClosingError();
                    errors = _errors;
                }

                node = new BlankNode(ref _idNext, _curs.TokCur);
            }
            else
            {
                node = ParseExpr(Precedence.None);
                if (_curs.TidCur != TokKind.Eof)
                {
                    PostError(_curs.TokCur, TexlStrings.ErrBadToken);
                }

                _after = _after == null ? new SourceList(ParseTrivia()) : new SourceList(new SpreadSource(_after.Sources), new SpreadSource(ParseTrivia()));

                // This checks for and provides an error message for any block comments missing a closing '*/'
                PostBlockCommentMissingClosingError();

                errors = _errors;
            }

            // The top node (of the parse tree) should end up with the biggest id. We use this fact when binding.
            Contracts.Assert(node.Id == _idNext - 1);

            return node;
        }

        private void PostBlockCommentMissingClosingError()
        {
            var openBlockComment = _comments.LastOrDefault(cm => cm.IsOpenBlock == true);

            if (openBlockComment != null)
            {
                PostError(openBlockComment, TexlStrings.ErrMissingEndOfBlockComment);
            }
        }

        private ITexlSource ParseTrivia(TokenCursor cursor = null)
        {
            cursor = cursor ?? _curs;
            var sources = new List<ITexlSource>();

            if (_extraTrivia != null)
            {
                sources.Add(_extraTrivia);
                _extraTrivia = null;
            }

            bool triviaFound;
            do
            {
                triviaFound = false;
                var tokens = cursor.SkipWhitespace();
                if (tokens.Any())
                {
                    sources.Add(new WhitespaceSource(tokens));
                    triviaFound = true;
                }

                if (cursor.TidCur == TokKind.Comment)
                {
                    var comment = cursor.TokMove().As<CommentToken>();
                    sources.Add(new TokenSource(comment));

                    if (comment.IsOpenBlock)
                    {
                        PostError(comment, TexlStrings.ErrMissingEndOfBlockComment);
                    }

                    _comments.Add(comment);
                    triviaFound = true;
                }
            }
            while (triviaFound);

            if (sources.Count() == 1)
            {
                return sources.Single();
            }
            else
            {
                return new SpreadSource(sources);
            }
        }

        private void AddExtraTrivia(ITexlSource trivia)
        {
            if (_extraTrivia == null)
            {
                _extraTrivia = trivia;
            }
            else
            {
                _extraTrivia = new SpreadSource(_extraTrivia, trivia);
            }
        }

        // Parses the next (maximal) expression with precedence >= precMin.
        private TexlNode ParseExpr(Precedence precMin, TexlNode node = null)
        {
            // ParseOperand may accept PrefixUnary and higher, so ParseExpr should never be called
            // with precMin > Precedence.PrefixUnary - it will not correctly handle those cases.
            Contracts.Assert(precMin >= Precedence.None && precMin <= Precedence.PrefixUnary);

            try
            {
                // The parser is recursive. Deeply nested invocations (over 200 deep) and other
                // intentionally miscrafted rules can throw it off, causing stack overflows.
                // Ensure the product doesn't crash in such situations, but instead post
                // corresponding parse errors.
                if (node == null)
                {
                    if (++_depth > MaxAllowedExpressionDepth)
                    {
                        return CreateError(_curs.TokMove(), TexlStrings.ErrRuleNestedTooDeeply);
                    }

                    // Get the left operand.
                    node = ParseOperand();
                }

#if false
                Unit lastUnit = null;
                bool lastReciprocal = false;
#endif

                // Process operators and right operands as long as the precedence bound is satisfied.
                for (; ;)
                {
                    var leftTrivia = ParseTrivia();
                    Contracts.AssertValue(node);
                    Token tok;
                    TexlNode right;
                    Identifier identifier;
                    ITexlSource rightTrivia;

                    switch (_curs.TidCur)
                    {
                        case TokKind.PercentSign:
                            Contracts.Assert(precMin <= Precedence.PostfixUnary);
                            tok = _curs.TokMove();
                            node = new UnaryOpNode(
                                ref _idNext,
                                tok,
                                new SourceList(new NodeSource(node), new TokenSource(tok)),
                                UnaryOp.Percent,
                                node);
                            break;
                        case TokKind.Dot:
                        case TokKind.Bang:
                            Contracts.Assert(precMin <= Precedence.Primary);
                            if (node is DottedNameNode leftDotted && leftDotted.Token.Kind != _curs.TidCur && leftDotted.Token.Kind != TokKind.BracketOpen)
                            {
                                // Can't mix and match separators. E.g. A.B!C is invalid.
                                goto case TokKind.False;
                            }

                            tok = _curs.TokMove();
                            rightTrivia = ParseTrivia();
                            identifier = ParseIdentifier();
                            node = new DottedNameNode(
                                ref _idNext,
                                tok,
                                new SourceList(
                                    new NodeSource(node),
                                    new TokenSource(tok),
                                    new SpreadSource(rightTrivia),
                                    new IdentifierSource(identifier)),
                                node,
                                identifier,
                                null);
                            if (node.Depth > MaxAllowedExpressionDepth)
                            {
                                return CreateError(node.Token, TexlStrings.ErrRuleNestedTooDeeply);
                            }

                            break;

                        case TokKind.Caret:
                            Contracts.Assert(precMin <= Precedence.Power);

                            node = ParseBinary(node, leftTrivia, BinaryOp.Power, Precedence.PrefixUnary);
                            break;

                        case TokKind.Mul:
                            if (precMin > Precedence.Mul)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Mul, Precedence.Mul + 1);
                            break;

                        case TokKind.Div:
                            if (precMin > Precedence.Mul)
                            {
                                goto default;
                            }

                            tok = _curs.TokMove();
                            rightTrivia = ParseTrivia();
                            right = ParseExpr(Precedence.Mul + 1);
                            node = MakeBinary(BinaryOp.Div, node, leftTrivia, tok, rightTrivia, right);
                            break;

                        case TokKind.Sub:
                            if (precMin > Precedence.Add)
                            {
                                goto default;
                            }

                            tok = _curs.TokMove();
                            rightTrivia = ParseTrivia();
                            right = ParseExpr(Precedence.Add + 1);
                            right = new UnaryOpNode(ref _idNext, tok, right.SourceList, UnaryOp.Minus, right);
                            node = MakeBinary(BinaryOp.Add, node, leftTrivia, tok, rightTrivia, right);
                            break;

                        case TokKind.Add:
                            if (precMin > Precedence.Add)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Add, Precedence.Add + 1);
                            break;

                        case TokKind.Ampersand:
                            if (precMin > Precedence.Concat)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Concat, Precedence.Concat + 1);
                            break;

                        case TokKind.KeyAnd:
                        case TokKind.And:
                            if (precMin > Precedence.And)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.And, Precedence.And + 1);
                            break;

                        case TokKind.KeyOr:
                        case TokKind.Or:
                            if (precMin > Precedence.Or)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Or, Precedence.Or + 1);
                            break;

                        // Comparison operators
                        // expr = expr
                        // expr <> expr
                        case TokKind.Equ:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Equal, Precedence.Compare + 1);
                            break;

                        case TokKind.LssGrt:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.NotEqual, Precedence.Compare + 1);
                            break;

                        // expr < expr
                        case TokKind.Lss:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Less, Precedence.Compare + 1);
                            break;

                        // expr <= expr
                        case TokKind.LssEqu:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.LessEqual, Precedence.Compare + 1);
                            break;

                        // expr > expr
                        case TokKind.Grt:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Greater, Precedence.Compare + 1);
                            break;

                        // expr >= expr
                        case TokKind.GrtEqu:
                            if (precMin > Precedence.Compare)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.GreaterEqual, Precedence.Compare + 1);
                            break;

                        case TokKind.Ident:
                            if (node is DecLitNode || node is NumLitNode)
                            {
                                tok = _curs.TokCur;
                                var unitsNode = ParseUnits(node, leftTrivia);

                                if (unitsNode != null)
                                {
                                    rightTrivia = ParseTrivia();
                                    node = MakeBinary(BinaryOp.Units, node, leftTrivia, tok, rightTrivia, unitsNode);
                                    break;
                                }
                            }

                            // wasn't units, fall through
                            goto case TokKind.NumLit;

                        case TokKind.NumLit:
                        case TokKind.DecLit:
                        case TokKind.StrLit:
                        case TokKind.True:
                        case TokKind.False:
                            PostError(_curs.TokCur, TexlStrings.ErrOperatorExpected);
                            tok = _curs.TokMove();

                            // Stop recursing if we reach a semicolon
                            if (_curs.TidCur == TokKind.Semicolon && _flagsMode.Peek().HasFlag(Flags.NamedFormulas) &&
                                !_flagsMode.Peek().HasFlag(Flags.EnableExpressionChaining))
                            {
                                return node;
                            }

                            rightTrivia = ParseTrivia();
                            right = ParseExpr(Precedence.Error);
                            node = MakeBinary(BinaryOp.Error, node, leftTrivia, tok, rightTrivia, right);
                            break;

                        case TokKind.ParenOpen:
                            if (node is not DottedNameNode dotted ||
                                !dotted.HasPossibleNamespaceQualifier)
                            {
                                goto default;
                            }

                            node = ParseInvocationWithNamespace(dotted);
                            break;

                        case TokKind.In:
                            if (precMin > Precedence.In)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.In, Precedence.In + 1);
                            break;

                        case TokKind.Exactin:
                            if (precMin > Precedence.In)
                            {
                                goto default;
                            }

                            node = ParseBinary(node, leftTrivia, BinaryOp.Exactin, Precedence.In + 1);
                            break;

                        case TokKind.As:
                            if (precMin > Precedence.As)
                            {
                                goto default;
                            }

                            node = ParseAs(node, leftTrivia);
                            break;

                        case TokKind.Semicolon:
                            _hasSemicolon = true;
                            if (_flagsMode.Peek().HasFlag(Flags.NamedFormulas) && !_flagsMode.Peek().HasFlag(Flags.EnableExpressionChaining))
                            {
                                goto default;
                            }

                            // Only allow this when expression chaining is enabled (e.g. in behavior rules).
                            if ((_flagsMode.Peek() & Flags.EnableExpressionChaining) == 0)
                            {
                                goto case TokKind.False;
                            }

                            if (precMin > Precedence.None)
                            {
                                goto default;
                            }

                            node = ParseExprChain(node, leftTrivia);
                            break;

                        case TokKind.BracketOpen:
                            // Note we explicitly forbid [@foo][@bar], and also A!B!C[@foo], since these are syntactically nonsensical at the moment.
                            if (node is not FirstNameNode first || first.Ident.AtToken != null || _curs.TidPeek() != TokKind.At)
                            {
                                goto default;
                            }

                            if (_features.DisableRowScopeDisambiguationSyntax)
                            {
                                PostError(_curs.TokCur, errKey: TexlStrings.ErrDeprecated);
                            }

                            node = ParseScopeField(first);
                            break;

                        case TokKind.Comment:
                            Contracts.Assert(false, "A stray comment was found");
                            _curs.TokMove();
                            return node;

                        case TokKind.Eof:
                            if (_after == null)
                            {
                                _after = new SourceList(leftTrivia);
                            }
                            else
                            {
                                _after = new SourceList(new SpreadSource(_after.Sources), new SpreadSource(leftTrivia));
                            }

                            return node;
                        default:
                            AddExtraTrivia(leftTrivia);
                            return node;
                    }
                }
            }
            finally
            {
                --_depth;
            }
        }

        private TexlNode ParseBinary(TexlNode left, ITexlSource leftTrivia, BinaryOp op, Precedence precedence)
        {
            var opToken = _curs.TokMove();
            var rightTrivia = ParseTrivia();
            var right = ParseExpr(precedence);

            return MakeBinary(op, left, leftTrivia, opToken, rightTrivia, right);
        }

        private TexlNode MakeBinary(BinaryOp op, TexlNode left, ITexlSource leftTrivia, Token opToken, ITexlSource rightTrivia, TexlNode right)
        {
            return new BinaryOpNode(
                ref _idNext,
                opToken,
                new SourceList(
                    new NodeSource(left),
                    new SpreadSource(leftTrivia),
                    new TokenSource(opToken),
                    new SpreadSource(rightTrivia),
                    new NodeSource(right)),
                op,
                left,
                right);
        }

        private TexlNode ParseAs(TexlNode left, ITexlSource leftTrivia)
        {
            var opToken = _curs.TokMove();
            var rightTrivia = ParseTrivia();
            var rhsIdentifier = ParseIdentifier();

            return new AsNode(
                ref _idNext,
                opToken,
                new SourceList(
                    new NodeSource(left),
                    new SpreadSource(leftTrivia),
                    new TokenSource(opToken),
                    new SpreadSource(rightTrivia),
                    new IdentifierSource(rhsIdentifier)),
                left,
                rhsIdentifier);
        }

        private TexlNode ParseUnits(TexlNode node, ITexlSource leftTrivia)
        {
            Contracts.AssertValue(node);

            List<(Unit unit, int power)> units = new List<(Unit unit, int power)>();    

            bool nextIdent = true;
            int reciprocal = 1;
            bool parens = false;
            int lastGoodTokenIndex = _curs.ItokCur;

            for (; ;)
            {
                leftTrivia = ParseTrivia();

                switch (_curs.TidCur)
                {
                    case TokKind.Ident:
                        if (nextIdent)
                        {
                            var unit = UnitsService.LookUpUnit(_curs.TokCur.ToString());
                            if (unit != null)
                            {
                                units.Add((unit, reciprocal));
                                nextIdent = false;
                                lastGoodTokenIndex = _curs.ItokCur;
                                break;
                            }
                        }

                        goto default;

                    case TokKind.Mul:
                        if (!nextIdent && (reciprocal == 1 || (reciprocal == -1 && parens)))
                        {
                            nextIdent = true;
                            break;
                        }

                        goto default;

                    case TokKind.Div:
                        if (!nextIdent)
                        {
                            nextIdent = true;
                            reciprocal = -1;
                            break;
                        }

                        goto default;

                    case TokKind.ParenOpen:
                        if (reciprocal == -1 && !parens)
                        {
                            parens = true;
                            break;
                        }

                        goto default;

                    case TokKind.ParenClose:
                        if (parens)
                        {
                            lastGoodTokenIndex = _curs.ItokCur;
                        }

                        goto default;

                    case TokKind.Caret:
                        if (!nextIdent)
                        {
                            var sign = 1;

                            _curs.TokMove();
                            ParseTrivia();

                            if (_curs.TidCur == TokKind.Sub)
                            {
                                sign = -1;
                                _curs.TokMove();
                                ParseTrivia();
                            }

                            if (_curs.TidCur == TokKind.DecLit || _curs.TidCur == TokKind.NumLit)
                            {
                                int power = _curs.TidCur == TokKind.DecLit ? (int)((DecLitToken)_curs.TokCur).Value : (int)((NumLitToken)_curs.TokCur).Value;
                                units[units.Count - 1] = (units.Last().unit, power * reciprocal * sign);
                                lastGoodTokenIndex = _curs.ItokCur;
                                break;
                            }
                        }

                        goto default;

                    default:
                        _curs.MoveTo(lastGoodTokenIndex);

                        if (units.Count != 0)
                        {
                            var unitsNode = new UnitsLitNode(ref _idNext, _curs.TokCur, new SourceList(new NodeSource(node), new TokenSource(_curs.TokCur), new SpreadSource(leftTrivia)), new UnitInfo(units));
                            _curs.TokMove();
                            return unitsNode;
                        }
                        else
                        {
                            return null;
                        }
                }

                _curs.TokMove();
            }
        }

        private TexlNode ParseOperand()
        {
            ITexlSource trivia;
            switch (_curs.TidCur)
            {
                // (Expr)
                case TokKind.ParenOpen:
                    return ParseParenExpr();

                // {id:Expr*}
                case TokKind.CurlyOpen:
                    return ParseRecordExpr(new SpreadSource());

                // [Expr*]
                // [@name]
                case TokKind.BracketOpen:
                    if (_curs.TidPeek() == TokKind.At)
                    {
                        return ParseBracketIdentifierAsFirstName(accountForAllPrecedenceTokens: true);
                    }

                    return ParseTableExpr();

                // -Expr
                case TokKind.Sub:
                    return ParseUnary(UnaryOp.Minus);

                // not Expr
                case TokKind.KeyNot:
                case TokKind.Bang:
                    return ParseUnary(UnaryOp.Not);

                // Pre unit symbol
                case TokKind.UnitPreSymbol:
                    var node = ParseUnitPreSymbol();

                    if (node != null)
                    {
                        return node;
                    }

                    goto default;

                // Literals
                case TokKind.NumLit:
                    return new NumLitNode(ref _idNext, _curs.TokMove().As<NumLitToken>());
                case TokKind.DecLit:
                    return new DecLitNode(ref _idNext, _curs.TokMove().As<DecLitToken>());
                case TokKind.True:
                case TokKind.False:
                    return new BoolLitNode(ref _idNext, _curs.TokMove());
                case TokKind.StrInterpStart:
                    var res = ParseStringInterpolation();
                    var tokCur = _curs.TokCur;
                    return res;
                case TokKind.StrLit:
                    return new StrLitNode(ref _idNext, _curs.TokMove().As<StrLitToken>());

                // Names
                case TokKind.Ident:
                    var ident = ParseIdentifier();

                    if (AfterSpaceTokenId() == TokKind.ParenOpen)
                    {
                        if (ident.Token.As<IdentToken>().Name.Value == LanguageConstants.TypeLiteralInvariantName && _features.IsUserDefinedTypesEnabled)
                        {
                            var typeLiteralNode = ParseTypeLiteral(ident);

                            if (!typeLiteralNode.IsValid(out var err))
                            {
                                CollectionUtils.Add(ref _errors, err);
                            }

                            return typeLiteralNode;
                        }

                        trivia = ParseTrivia();

                        return ParseInvocation(ident, trivia, null);
                    }

                    if (AfterSpaceTokenId() == TokKind.At)
                    {
                        trivia = ParseTrivia();
                        return ParseRecordExpr(trivia, ident);
                    }

                    return new FirstNameNode(ref _idNext, ident.Token, ident);

                // Parent
                case TokKind.Parent:
                    return new ParentNode(ref _idNext, _curs.TokMove());

                // Self
                case TokKind.Self:
                    return new SelfNode(ref _idNext, _curs.TokMove());

                case TokKind.Eof:
                    return CreateError(_curs.TokCur, TexlStrings.ErrOperandExpected);

                case TokKind.Semicolon:
                    return CreateError(_curs.TokCur, TexlStrings.ErrOperandExpected);

                case TokKind.Error:
                    var errorToken = _curs.TokMove().As<ErrorToken>();
                    var args = errorToken.ResourceKeyFormatStringArgs;
                    if (args == null || args.Length == 0)
                    {
                        return CreateError(errorToken, errorToken.DetailErrorKey ?? TexlStrings.ErrBadToken);
                    }

                    return CreateError(errorToken, errorToken.DetailErrorKey ?? TexlStrings.ErrBadToken, args);

                case TokKind.Comment:
                    Contracts.Assert(false, "A stray comment was found");
                    _curs.TokMove();
                    return ParseOperand();

                // Any other input should cause parsing errors.
                default:
                    return CreateError(_curs.TokMove(), TexlStrings.ErrBadToken);
            }
        }

        private TokKind AfterSpaceTokenId()
        {
            var split = _curs.Split();
            ParseTrivia(split);
            return split.TidCur;
        }

        private TexlNode ParseUnitPreSymbol()
        {
            var startIndex = _curs.ItokCur;

            var tok = _curs.TokMove();
            var rightTrivia = ParseTrivia();
            TexlNode numNode = null;

            if (_curs.TidCur == TokKind.NumLit)
            {
                numNode = new NumLitNode(ref _idNext, _curs.TokMove().As<NumLitToken>());
            }
            else if (_curs.TidCur == TokKind.DecLit)
            {
                numNode = new DecLitNode(ref _idNext, _curs.TokMove().As<DecLitToken>());
            }
            else
            {
                _curs.MoveTo(startIndex);
                return null;
            }

            var unit = UnitsService.LookUpPreSymbol(tok.As<UnitsPreSymbolToken>().Symbol);

            var unitsNode = new UnitsLitNode(ref _idNext, _curs.TokCur, new SourceList(new TokenSource(tok), new TokenSource(_curs.TokCur)), new UnitInfo(unit, 1));

            return MakeBinary(BinaryOp.Units, numNode, rightTrivia, tok, rightTrivia, unitsNode);
        }

        private TexlNode ParseUnary(UnaryOp op)
        {
            var tok = _curs.TokMove();
            var rightTrivia = ParseTrivia();
            var right = ParseExpr(Precedence.PrefixUnary);

            return new UnaryOpNode(
                ref _idNext,
                tok,
                new SourceList(
                    new TokenSource(tok),
                    rightTrivia,
                    new NodeSource(right)),
                op,
                right);
        }

        // Parses an identifier delimited by brackets, e.g. [@foo]
        private FirstNameNode ParseBracketIdentifierAsFirstName(bool accountForAllPrecedenceTokens = false)
        {
            Contracts.Assert(_curs.TidCur == TokKind.BracketOpen);
            Contracts.Assert(_curs.TidPeek() == TokKind.At);

            var bracketOpen = _curs.TokMove();
            var at = _curs.TokMove();

            var ident = ParseIdentifier(at);
            var bracketClose = _curs.TokMove();

            if (bracketClose.Kind != TokKind.BracketClose)
            {
                ErrorTid(bracketClose, TokKind.BracketClose);
            }

            return new FirstNameNode(
                ref _idNext,
                ident.Token,
                new SourceList(
                    new TokenSource(bracketOpen),
                    new TokenSource(at),
                    new IdentifierSource(ident),
                    new TokenSource(bracketClose)),
                ident);
        }

        // Parses the RHS of a scope field. E.g., [@bar] in "foo[@bar]"
        private DottedNameNode ParseScopeField(FirstNameNode lhs)
        {
            Contracts.AssertValue(lhs);
            Contracts.Assert(_curs.TidCur == TokKind.BracketOpen);
            Contracts.Assert(_curs.TidPeek() == TokKind.At);

            var bracketOpen = _curs.TokCur;

            // Parse the rhs of the dotted name
            var rhs = ParseBracketIdentifierAsFirstName();

            // Form the dotted name
            return new DottedNameNode(
                ref _idNext,
                bracketOpen,
                new SourceList(new NodeSource(lhs), new NodeSource(rhs)),
                lhs,
                rhs.Ident,
                rhs);
        }

        private Identifier ParseIdentifier(Token at = null)
        {
            Contracts.AssertValueOrNull(at);

            IdentToken tok;

            if (_curs.TidCur == TokKind.Ident)
            {
                tok = _curs.TokMove().As<IdentToken>();
                if (tok.IsModified)
                {
                    PostError(tok, TexlStrings.ErrEmptyInvalidIdentifier);
                }
                else if (tok.HasDelimiterStart && !tok.HasDelimiterEnd)
                {
                    PostError(tok, TexlStrings.ErrClosingIdentifierExpected);
                }
            }
            else
            {
                ErrorTid(_curs.TokCur, TokKind.Ident);
                var ich = _curs.TokCur.Span.Min;
                tok = new IdentToken(string.Empty, new Span(ich, ich));
            }

            return new Identifier(at, tok);
        }

        private TexlNode ParseStringInterpolation()
        {
            Contracts.Assert(_curs.TidCur == TokKind.StrInterpStart);
            var startToken = _curs.TokMove();

            var strInterpStart = startToken;
            var strInterpTrivia = ParseTrivia();

            var arguments = new List<TexlNode>();
            var sourceList = new List<ITexlSource>
            {
                new TokenSource(strInterpStart),
                strInterpTrivia
            };

            if (_curs.TidCur == TokKind.StrInterpEnd)
            {
                var tokenEnd = _curs.TokMove();
                sourceList.Add(new TokenSource(tokenEnd));

                return new StrInterpNode(ref _idNext, strInterpStart, new SourceList(sourceList), new TexlNode[0], tokenEnd);
            }

            for (var i = 0; ; i++)
            {
                if (_curs.TidCur == TokKind.IslandStart)
                {
                    var islandStart = _curs.TokMove();
                    sourceList.Add(new TokenSource(islandStart));
                    sourceList.Add(ParseTrivia());

                    if (_curs.TidCur == TokKind.IslandEnd)
                    {
                        arguments.Add(CreateError(_curs.TokCur, TexlStrings.ErrEmptyIsland));
                    }
                }
                else if (_curs.TidCur == TokKind.IslandEnd)
                {
                    var islandEnd = _curs.TokMove();
                    sourceList.Add(new TokenSource(islandEnd));
                    sourceList.Add(ParseTrivia());
                }
                else if (_curs.TidCur == TokKind.Eof || (_curs.TidCur == TokKind.Semicolon && _flagsMode.Peek().HasFlag(Flags.NamedFormulas)))
                {
                    var error = CreateError(_curs.TokCur, TexlStrings.ErrBadToken);
                    arguments.Add(error);
                    sourceList.Add(new NodeSource(error));
                    sourceList.Add(ParseTrivia());
                    return new StrInterpNode(
                        ref _idNext,
                        strInterpStart,
                        new SourceList(sourceList),
                        arguments.ToArray(),
                        _curs.TokCur);
                }
                else if (_curs.TidCur == TokKind.StrInterpEnd)
                {
                    break;
                }
                else
                {
                    var argument = ParseExpr(Precedence.None);
                    arguments.Add(argument);
                    sourceList.Add(new NodeSource(argument));
                    sourceList.Add(ParseTrivia());
                }
            }

            Contracts.Assert(_curs.TidCur == TokKind.StrInterpEnd || _curs.TidCur == TokKind.Eof || _curs.TidCur == TokKind.Semicolon);

            Token strInterpEnd = null;
            if (_curs.TidCur == TokKind.StrInterpEnd)
            {
                strInterpEnd = TokEat(TokKind.StrInterpEnd);
            }

            if (strInterpEnd != null)
            {
                sourceList.Add(new TokenSource(strInterpEnd));
            }

            return new StrInterpNode(
                ref _idNext,
                strInterpStart,
                new SourceList(sourceList),
                arguments.ToArray(),
                strInterpEnd);
        }

        // Parse a namespace-qualified invocation, e.g. Facebook.GetFriends()
        private CallNode ParseInvocationWithNamespace(DottedNameNode dotted)
        {
            Contracts.Assert(dotted.HasPossibleNamespaceQualifier);

            var path = dotted.ToDPath();
            Contracts.Assert(path.IsValid);
            Contracts.Assert(!path.IsRoot);
            Contracts.Assert(!path.Parent.IsRoot);

            var head = new Identifier(path.Parent, null, dotted.Right.Token);
            Contracts.Assert(_curs.TidCur == TokKind.ParenOpen);

            return ParseInvocation(head, ParseTrivia(), dotted);
        }

        private CallNode ParseInvocation(Identifier head, ITexlSource headTrivia, TexlNode headNode)
        {
            Contracts.AssertValue(head);
            Contracts.AssertValueOrNull(headNode);
            Contracts.Assert(_curs.TidCur == TokKind.ParenOpen);

            var leftParen = _curs.TokMove();
            var leftTrivia = ParseTrivia();
            if (_curs.TidCur == TokKind.ParenClose)
            {
                var rightParen = _curs.TokMove();
                var right = new ListNode(
                    ref _idNext,
                    _curs.TokCur,
                    new TexlNode[0],
                    null,
                    new SourceList(
                        new TokenSource(leftParen),
                        leftTrivia,
                        new TokenSource(rightParen)));

                var sources = new List<ITexlSource>();
                if (headNode != null)
                {
                    sources.Add(new NodeSource(headNode));
                }
                else
                {
                    sources.Add(new IdentifierSource(head));
                }

                sources.Add(headTrivia);
                sources.Add(new NodeSource(right));

                return new CallNode(
                    ref _idNext,
                    leftParen,
                    new SourceList(sources),
                    head,
                    headNode,
                    right,
                    rightParen);
            }

            var rgtokCommas = new List<Token>();
            var arguments = new List<TexlNode>();
            var sourceList = new List<ITexlSource>
            {
                new TokenSource(leftParen),
                leftTrivia
            };
            for (; ;)
            {
                while (_curs.TidCur == TokKind.Comma)
                {
                    var commaToken = _curs.TokMove();
                    arguments.Add(CreateError(commaToken, TexlStrings.ErrBadToken));
                    sourceList.Add(new TokenSource(commaToken));
                    sourceList.Add(ParseTrivia());
                    rgtokCommas.Add(commaToken);
                }

                var argument = ParseExpr(Precedence.None);
                arguments.Add(argument);
                sourceList.Add(new NodeSource(argument));
                sourceList.Add(ParseTrivia());

                if (_curs.TidCur != TokKind.Comma)
                {
                    break;
                }

                var comma = _curs.TokMove();
                rgtokCommas.Add(comma);
                sourceList.Add(new TokenSource(comma));
                sourceList.Add(ParseTrivia());
            }

            var parenClose = TokEat(TokKind.ParenClose);
            if (parenClose != null)
            {
                sourceList.Add(new TokenSource(parenClose));
            }

            var list = new ListNode(
                ref _idNext,
                leftParen,
                arguments.ToArray(),
                CollectionUtils.ToArray(rgtokCommas),
                new SourceList(sourceList));

            ITexlSource headNodeSource = new IdentifierSource(head);
            if (headNode != null)
            {
                headNodeSource = new NodeSource(headNode);
            }

            return new CallNode(
                ref _idNext,
                leftParen,
                new SourceList(
                    headNodeSource,
                    headTrivia,
                    new NodeSource(list)),
                head,
                headNode,
                list,
                parenClose);
        }

        private TexlNode ParseExprChain(TexlNode node, ITexlSource leftTrivia)
        {
            Contracts.AssertValue(node);
            Contracts.Assert(_curs.TidCur == TokKind.Semicolon);

            var delimiters = new List<Token>(1);
            var expressions = new List<TexlNode>(2)
            {
                node
            };

            var sourceList = new List<ITexlSource>
            {
                new NodeSource(node),
                leftTrivia
            };

            while (_curs.TidCur == TokKind.Semicolon)
            {
                var delimiter = _curs.TokMove();
                delimiters.Add(delimiter);
                sourceList.Add(new TokenSource(delimiter));
                sourceList.Add(ParseTrivia());

                if (_curs.TidCur == TokKind.Eof || _curs.TidCur == TokKind.Comma || _curs.TidCur == TokKind.ParenClose || _curs.TidCur == TokKind.CurlyClose)
                {
                    break;
                }

                // SingleExpr here means we don't want chains on the RHS, but individual expressions.
                var expression = ParseExpr(Precedence.SingleExpr);
                expressions.Add(expression);
                sourceList.Add(new NodeSource(expression));
                sourceList.Add(ParseTrivia());
            }

            return new VariadicOpNode(
                ref _idNext,
                VariadicOp.Chain,
                expressions.ToArray(),
                delimiters.ToArray(),
                new SourceList(sourceList));
        }

        // Parse a record expression of the form: {id:expr, id:expr, ...}
        // or of the form ident@{id:expr, id:expr}
        private RecordNode ParseRecordExpr(ITexlSource sourceRestrictionTrivia, Identifier sourceRestriction = null)
        {
            Contracts.Assert(_curs.TidCur == TokKind.CurlyOpen || _curs.TidCur == TokKind.At);
            Contracts.AssertValueOrNull(sourceRestriction);

            Token curlyClose;

            var commas = new List<Token>();
            var colons = new List<Token>();
            var ids = new List<Identifier>();
            var exprs = new List<TexlNode>();
            var sourceList = new List<ITexlSource>();
            TexlNode sourceRestrictionNode = null;

            var primaryToken = _curs.TokMove();

            if (primaryToken.Kind == TokKind.At)
            {
                Contracts.AssertValue(sourceRestriction);
                sourceList.Add(sourceRestrictionTrivia);
                sourceList.Add(new TokenSource(primaryToken));
                sourceList.Add(ParseTrivia());

                primaryToken = sourceRestriction.Token;
                sourceRestrictionNode = new FirstNameNode(ref _idNext, sourceRestriction.Token, sourceRestriction);

                if (_curs.TidCur != TokKind.CurlyOpen)
                {
                    ErrorTid(_curs.TokCur, TokKind.CurlyOpen);
                    curlyClose = TokEat(TokKind.CurlyClose);
                    return new RecordNode(
                        ref _idNext,
                        sourceRestriction.Token,
                        new SourceList(
                            new SpreadSource(sourceList),
                            curlyClose != null ? (ITexlSource)new TokenSource(curlyClose) : new SpreadSource()),
                        ids.ToArray(),
                        exprs.ToArray(),
                        null,
                        null,
                        curlyClose,
                        sourceRestrictionNode);
                }

                sourceList.Add(new TokenSource(_curs.TokMove()));
                sourceList.Add(ParseTrivia());
            }
            else
            {
                sourceList.Add(new TokenSource(primaryToken));
                sourceList.Add(ParseTrivia());
            }

            while (_curs.TidCur != TokKind.CurlyClose)
            {
                // id
                var ident = ParseIdentifier();
                sourceList.Add(new IdentifierSource(ident));
                sourceList.Add(ParseTrivia());

                // :
                if (_curs.TidCur != TokKind.Colon)
                {
                    ErrorTid(_curs.TokCur, TokKind.Colon);
                    var errorToken = _curs.TokMove();
                    TexlNode errorExp = CreateError(errorToken, TexlStrings.ErrColonExpected);
                    sourceList.Add(new TokenSource(errorToken));
                    sourceList.Add(ParseTrivia());
                    ids.Add(ident);
                    exprs.Add(errorExp);
                    break;
                }

                var colon = _curs.TokMove();
                colons.Add(colon);
                sourceList.Add(new TokenSource(colon));
                sourceList.Add(ParseTrivia());

                // expr
                // SingleExpr here means we don't want chains, but individual expressions.
                var expr = ParseExpr(Precedence.SingleExpr);

                ids.Add(ident);
                exprs.Add(expr);
                sourceList.Add(new NodeSource(expr));
                sourceList.Add(ParseTrivia());

                // ,
                if (_curs.TidCur != TokKind.Comma)
                {
                    break;
                }

                var comma = _curs.TokMove();
                commas.Add(comma);
                sourceList.Add(new TokenSource(comma));
                sourceList.Add(ParseTrivia());

                if (_curs.TidCur == TokKind.CurlyClose)
                {
                    TexlNode errorExp = CreateError(comma, TexlStrings.ErrColonExpected);
                    exprs.Add(errorExp);
                    ids.Add(ParseIdentifier());
                }
            }

            Contracts.Assert(ids.Count == exprs.Count);

            var commaArray = commas?.ToArray();
            var colonArray = colons?.ToArray();

            curlyClose = TokEat(TokKind.CurlyClose);
            if (curlyClose != null)
            {
                sourceList.Add(new TokenSource(curlyClose));
            }

            return new RecordNode(
                ref _idNext,
                primaryToken,
                new SourceList(sourceList),
                ids.ToArray(),
                exprs.ToArray(),
                commaArray,
                colonArray,
                curlyClose,
                sourceRestrictionNode);
        }

        // Parse a table expression. The only currently supported form is: [expr, expr, ...]
        private TableNode ParseTableExpr()
        {
            Contracts.Assert(_curs.TidCur == TokKind.BracketOpen);
            var sourceList = new List<ITexlSource>();

            var tok = _curs.TokMove();
            sourceList.Add(new TokenSource(tok));
            sourceList.Add(ParseTrivia());

            var commas = new List<Token>();
            var expressions = new List<TexlNode>();

            while (_curs.TidCur != TokKind.BracketClose)
            {
                // expr
                // SingleExpr here means we don't want chains, but individual expressions.
                var expression = ParseExpr(Precedence.SingleExpr);
                expressions.Add(expression);
                sourceList.Add(new NodeSource(expression));
                sourceList.Add(ParseTrivia());

                // ,
                if (_curs.TidCur != TokKind.Comma)
                {
                    break;
                }

                var comma = _curs.TokMove();
                commas.Add(comma);
                sourceList.Add(new TokenSource(comma));
                sourceList.Add(ParseTrivia());
            }

            var commaArray = commas?.ToArray();

            var bracketClose = TokEat(TokKind.BracketClose);
            if (bracketClose != null)
            {
                sourceList.Add(new TokenSource(bracketClose));
            }

            return new TableNode(
                ref _idNext,
                tok,
                new SourceList(sourceList),
                expressions.ToArray(),
                commaArray,
                bracketClose);
        }

        private TexlNode ParseParenExpr()
        {
            Contracts.Assert(_curs.TidCur == TokKind.ParenOpen);

            var open = _curs.TokMove();
            var before = ParseTrivia();

            // SingleExpr here means we don't want chains, but individual expressions.
            var node = ParseExpr(Precedence.SingleExpr);
            var after = ParseTrivia();
            var close = TokEat(TokKind.ParenClose);

            var sources = new List<ITexlSource>
            {
                new TokenSource(open),
                before,
                new SpreadSource(node.SourceList.Sources),
                after
            };
            if (close != null)
            {
                sources.Add(new TokenSource(close));
            }

            node.Parser_SetSourceList(new SourceList(new SpreadSource(sources)));
            return node;
        }

        private ErrorNode CreateError(Token tok, ErrorResourceKey errKey, object[] args)
        {
            Contracts.AssertValue(tok);
            Contracts.AssertValue(args);

            var err = PostError(tok, errKey, args);
            return new ErrorNode(ref _idNext, tok, err.ShortMessage, args);
        }

        private ErrorNode CreateError(Token tok, ErrorResourceKey errKey)
        {
            Contracts.AssertValue(tok);

            var err = PostError(tok, errKey);
            return new ErrorNode(ref _idNext, tok, err.ShortMessage);
        }

        private TexlError PostError(Token tok, ErrorResourceKey errKey)
        {
            Contracts.AssertValue(tok);
            Contracts.AssertValue(errKey.Key);

            var err = new TexlError(tok, DocumentErrorSeverity.Critical, errKey);
            CollectionUtils.Add(ref _errors, err);
            return err;
        }

        private TexlError PostError(Token tok, ErrorResourceKey errKey, params object[] args)
        {
            Contracts.AssertValue(tok);
            Contracts.AssertValue(errKey.Key);
            Contracts.AssertValueOrNull(args);

            var err = new TexlError(tok, DocumentErrorSeverity.Critical, errKey, args);
            CollectionUtils.Add(ref _errors, err);

            return err;
        }

        /// <summary>
        /// Eats a token of the given kind.
        /// If the token is not the right kind, reports an error and leaves it.
        /// </summary>
        /// <param name="tid">TokenKind.</param>
        /// <returns>True if the token is of given kind.</returns>
        private bool EatTid(TokKind tid)
        {
            if (_curs.TidCur == tid)
            {
                _curs.TokMove();
                return true;
            }

            ErrorTid(_curs.TokCur, tid);
            return false;
        }

        /// <summary>
        /// Returns the current token if it's of the given kind and moves to the next token.
        /// If the token is not the right kind, reports an error, leaves the token, and returns null.
        /// </summary>
        /// <param name="tid">TokenKind.</param>
        /// <param name="addError">Will not add token mis-match error when false.</param>
        /// <returns>Returns the current token or null.</returns>
        private Token TokEat(TokKind tid, bool addError = true)
        {
            if (_curs.TidCur == tid)
            {
                return _curs.TokMove();
            }

            if (addError)
            {
                ErrorTid(_curs.TokCur, tid);
            }

            return null;
        }

        private void ErrorTid(Token tok, TokKind tidWanted)
        {
            Contracts.Assert(tidWanted != tok.Kind);

            PostError(tok, TexlStrings.ErrExpectedFound_Ex_Fnd, tok, tidWanted);
        }

        // Gets the string corresponding to token kinds used in binary or unary nodes.
        internal static string GetTokString(TokKind kind)
        {
            switch (kind)
            {
                case TokKind.And:
                    return TexlLexer.PunctuatorAnd;
                case TokKind.Or:
                    return TexlLexer.PunctuatorOr;
                case TokKind.Bang:
                    return TexlLexer.PunctuatorBang;
                case TokKind.Add:
                    return TexlLexer.PunctuatorAdd;
                case TokKind.Sub:
                    return TexlLexer.PunctuatorSub;
                case TokKind.Mul:
                    return TexlLexer.PunctuatorMul;
                case TokKind.Div:
                    return TexlLexer.PunctuatorDiv;
                case TokKind.Caret:
                    return TexlLexer.PunctuatorCaret;
                case TokKind.Ampersand:
                    return TexlLexer.PunctuatorAmpersand;
                case TokKind.PercentSign:
                    return TexlLexer.PunctuatorPercent;
                case TokKind.Equ:
                    return TexlLexer.PunctuatorEqual;
                case TokKind.Lss:
                    return TexlLexer.PunctuatorLess;
                case TokKind.LssEqu:
                    return TexlLexer.PunctuatorLessOrEqual;
                case TokKind.Grt:
                    return TexlLexer.PunctuatorGreater;
                case TokKind.GrtEqu:
                    return TexlLexer.PunctuatorGreaterOrEqual;
                case TokKind.LssGrt:
                    return TexlLexer.PunctuatorNotEqual;
                case TokKind.Dot:
                    return TexlLexer.PunctuatorDot;
                case TokKind.In:
                    return TexlLexer.KeywordIn;
                case TokKind.Exactin:
                    return TexlLexer.KeywordExactin;
                case TokKind.BracketOpen:
                    return TexlLexer.PunctuatorBracketOpen;
                case TokKind.KeyOr:
                    return TexlLexer.KeywordOr;
                case TokKind.KeyAnd:
                    return TexlLexer.KeywordAnd;
                case TokKind.KeyNot:
                    return TexlLexer.KeywordNot;
                case TokKind.As:
                    return TexlLexer.KeywordAs;
                default:
                    return string.Empty;
            }
        }

        /// <summary>
        /// Formats/Pretty Print the given expression text to more a readable form.
        /// </summary>
        /// <param name="text">Expression text to format.</param>
        /// <param name="flags">Optional flags to customize the behavior of underlying lexer and parser. By default, expression chaining is enabled.</param>
        /// <param name="features">Power Fx features.</param>
        /// <returns>Formatted expression text.</returns>
        public static string Format(string text, Flags flags = Flags.EnableExpressionChaining, Features features = null)
        {
            var result = ParseScript(
                text,
                features ?? Features.None,
                flags: flags);

            // Can't pretty print a script with errors.
            if (result.HasError)
            {
                return text;
            }

            return PrettyPrintVisitor.Format(result.Root, result.Before, result.After, text);
        }

        public static string FormatUserDefinitions(string text, ParserOptions options, Features features = null)
        {
            var result = ParseUserDefinitionScript(
                text,
                options,
                features ?? Features.None);

            // Can't pretty print a script with errors.
            if (result.HasErrors)
            {
                return text;
            }

            return PrettyPrintVisitor.FormatUserDefinitions(result, text);
        }
    }
}
