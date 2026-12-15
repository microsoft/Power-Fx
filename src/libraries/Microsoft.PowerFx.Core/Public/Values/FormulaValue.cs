// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.Diagnostics;
using System.Text;
using Microsoft.PowerFx.Core.IR;

namespace Microsoft.PowerFx.Types
{
    /// <summary>
    /// Represent a value in the formula expression. 
    /// </summary>
    [DebuggerDisplay("{ToObject().ToString()} ({Type})")]
    public abstract partial class FormulaValue
    {
        // We place the .New*() methods on FormulaValue for discoverability. 
        // If we're "marshalling" a T, we need a TypeMarshallerCache
        // Else, if we're "constructing" a Table/Record from existing FormulaValues, we don't need a marshaller.
        // We can use C# overloading to resolve. 

        // IR contextual information flows from Binding >> IR >> Values
        // In general the interpreter should trust that the binding had
        // the correct runtime types for all values.
        internal IRContext IRContext { get; }

        public FormulaType Type => IRContext.ResultType;

        internal FormulaValue(IRContext irContext)
        {
            IRContext = irContext;
        }

        /// <summary>
        /// Converts to a .net object so host can easily consume the value. 
        /// Primitives (string, boolean, numbers, etc) convert directly to their .net type. 
        /// Records convert to a strongly typed or dynamic object so field notation works. 
        /// Tables convert to an enumerable of records. 
        /// </summary>
        /// <remarks>
        /// Reliable for primitives, not for compound values (a failable TryToObject would have
        /// been better). Don't build new semantics, such as equality, on it.
        /// </remarks>
        /// <returns></returns>
        public abstract object ToObject();

        public abstract void Visit(IValueVisitor visitor);

        /// <summary>
        /// Before mutation operations, call MaybeShallowCopy() to make a copy of the value.
        /// For most values this is a no-op and will not make a copy. Only types which implement
        /// IMutationCopy will have the opportunity to provide a copy.
        /// </summary>
        /// <returns>Shallow copy of FormulaValue.</returns>
        public FormulaValue MaybeShallowCopy()
        {
            return CanShallowCopy && TryShallowCopy(out FormulaValue copy) ? copy : this;
        }

        public virtual bool TryShallowCopy(out FormulaValue copy)
        {
            copy = null;
            return false;
        }

        public virtual bool CanShallowCopy => false;

        public abstract void ToExpression(StringBuilder sb, FormulaValueSerializerSettings settings);

        /// <summary>
        /// Provides serialization. Return an expression that, when evaluated in the
        /// invariant locale, recreates an equivalent formula value, including its type. 
        /// This may not be the same as the expression used to originally create this type.
        /// </summary>
        /// <returns>Serialized expression.</returns>
        public string ToExpression()
        {
            var settings = new FormulaValueSerializerSettings();
            var sb = new StringBuilder();

            ToExpression(sb, settings);

            return sb.ToString();
        }

        public bool TryGetPrimitiveValue(out object val)
        {
            if (Type._type.IsPrimitive)
            {
                val = ToObject();
                return true;
            }

            val = null;
            return false;
        }

        /// <summary>
        /// Gets this value as a Boolean, treating <see cref="BlankValue"/> as false.
        /// </summary>
        /// <remarks>
        /// False is a pragmatic default for hosts consuming missing values. Check for
        /// <see cref="BlankValue"/> before extraction if missing must remain distinct from false.
        /// </remarks>
        public bool AsBoolean()
        {
            if (this is BlankValue)
            {
                return default;
            }

            if (TryGetPrimitiveValue(out object val))
            {
                if (val is bool b)
                {
                    return b;
                }
            }

            throw new InvalidOperationException($"Can't coerce to boolean from {this.Type._type.GetKindString()}");
        }

        /// <summary>
        /// Gets this numeric value as a double, treating <see cref="BlankValue"/> as zero.
        /// </summary>
        /// <remarks>
        /// Zero is a pragmatic default for hosts consuming missing values. Check for
        /// <see cref="BlankValue"/> before extraction if missing must remain distinct from zero.
        /// </remarks>
        public double AsDouble()
        {
            if (this is BlankValue)
            {
                return default;
            }

            if (TryGetPrimitiveValue(out object val))
            {
                if (val is double d1)
                {
                    return d1;
                }
                else if (val is decimal d2)
                {
                    return (double)d2;
                }
            }

            throw new InvalidOperationException($"Can't coerce to double from {this.Type._type.GetKindString()}");
        }

        /// <summary>
        /// Gets this numeric value as a decimal, treating <see cref="BlankValue"/> as zero.
        /// </summary>
        /// <remarks>
        /// Zero is a pragmatic default for hosts consuming missing values. Check for
        /// <see cref="BlankValue"/> before extraction if missing must remain distinct from zero.
        /// </remarks>
        public decimal AsDecimal()
        {
            if (this is BlankValue)
            {
                return default;
            }

            if (TryGetPrimitiveValue(out object val))
            {
                if (val is double d1)
                {
                    return (decimal)d1;
                }
                else if (val is decimal d2)
                {
                    return d2;
                }
            }

            throw new InvalidOperationException($"Can't coerce to decimal from {this.Type._type.GetKindString()}");
        }
    }
}
