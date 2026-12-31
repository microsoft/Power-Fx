// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Text;
using Microsoft.PowerFx.Core.Entities;
using Microsoft.PowerFx.Core.Types;
using Microsoft.PowerFx.Core.Utils;

namespace Microsoft.PowerFx.Types
{
    // Names used for types in UDTs and UDFs.
    // Every host will not support all of these, the host passes what they support into the Engine constructor.
    public static class BuiltInTypeNames
    {
        public static readonly DName Blank_None = new DName("None"); // can't be used, here to validate it isn't present in the symbol table
        public static readonly DName Boolean = new DName("Boolean");
        public static readonly DName Number_Float = new DName("Float");
        public static readonly DName Number_Alias = new DName("Number"); // alias for either Decimal or Float, every Engine needs one
        public static readonly DName Decimal = new DName("Decimal");
        public static readonly DName Date = new DName("Date");
        public static readonly DName Time = new DName("Time");
        public static readonly DName DateTime = new DName("DateTime");
        public static readonly DName DateTimeNoTimeZone_DateTimeTZInd = new DName("DateTimeTZInd");
        public static readonly DName String_Text = new DName("Text");
        public static readonly DName Guid = new DName("GUID");
        public static readonly DName Hyperlink = new DName("Hyperlink");
        public static readonly DName Color = new DName("Color");
        public static readonly DName UntypedObject_Dynamic = new DName("Dynamic");
        public static readonly DName Void = new DName("Void"); // can't be used except for the return type of a UDF, here to validate it isn't present in the symbol table
    }

    /// <summary>
    /// Base class for type of a Formula. 
    /// Formula Types are a class hiearchy.
    /// This is the small public surface over the internal <c>DType</c>, which remains the full-power
    /// representation that Power Apps still uses directly. Do not expose <c>DType</c> publicly.
    /// </summary>
    [DebuggerDisplay("{_type}")]
    [ThreadSafeImmutable]
    public abstract class FormulaType
    {
#pragma warning disable SA1300 // Element should begin with upper-case letter
        // Uses init to allow setting from derived constructors. Otherwise, is immutable.
        internal DType _type { get; private protected init; }
#pragma warning restore SA1300 // Element should begin with upper-case letter

        public static FormulaType Blank { get; } = new BlankType();

        // Well-known types 
        public static FormulaType Boolean { get; } = new BooleanType();

        // Despite the internal "Number" naming, this is actually the maker facing "Float" type. 
        // The maker facing type name "Number" can mean either Float or Decimal depending on the host's config.
        // "Number" was the term used when Power Fx was created, but we then later added Decimal
        // and didn't want to do the huge public change here and in all the host code that used floating point.
        public static FormulaType Number { get; } = new NumberType();

        public static FormulaType Decimal { get; } = new DecimalType();

        public static FormulaType String { get; } = new StringType();

        public static FormulaType Time { get; } = new TimeType();

        public static FormulaType Date { get; } = new DateType();

        public static FormulaType DateTime { get; } = new DateTimeType();

        public static FormulaType DateTimeNoTimeZone { get; } = new DateTimeNoTimeZoneType();

        public static FormulaType UntypedObject { get; } = new UntypedObjectType();

        public static FormulaType Hyperlink { get; } = new HyperlinkType();

        public static FormulaType Color { get; } = new ColorType();

        public static FormulaType Guid { get; } = new GuidType();

        public static FormulaType Unknown { get; } = new UnknownType();

        public static FormulaType Deferred { get; } = new DeferredType();

        public static FormulaType BindingError { get; } = new BindingErrorType();

        public static FormulaType Void { get; } = new Void();

        public static FormulaType Blob { get; } = new BlobType();

        /// <summary>
        /// Internal use only to represent an arbitrary (un-backed) option set value.
        /// Should be removed if possible.
        /// </summary>
        internal static FormulaType OptionSetValue { get; } = new OptionSetValueType();

        // chained by derived type 
        internal FormulaType(DType type)
        {
            _type = type;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="FormulaType"/> class.
        /// Used for subclasses that must set DType themselves.
        /// </summary>
        private protected FormulaType()
        {
        }

        // Entites may be recursive and their Dytype is tagged with additional schema metadata. 
        // Expand that metadata into a proper Dtype. 
        private static DType GetExpandedEntityType(DType expandEntityType, string relatedEntityPath)
        {
            Contracts.AssertValid(expandEntityType);
            Contracts.Assert(expandEntityType.HasExpandInfo);
            Contracts.AssertValue(relatedEntityPath);

            var expandEntityInfo = expandEntityType.ExpandInfo;

            if (expandEntityInfo.ParentDataSource is not IExternalTabularDataSource dsInfo)
            {
                return expandEntityType;
            }                        

            if (!expandEntityType.TryGetEntityDelegationMetadata(out var metadata))
            {
                // We need more metadata to bind this fully
                return DType.Error;
            }

            var type = expandEntityType.ExpandEntityType(metadata.Schema, metadata.Schema.AssociatedDataSources);
            Contracts.Assert(type.HasExpandInfo);

            // Update the datasource and relatedEntity path.
            type.ExpandInfo.UpdateEntityInfo(expandEntityInfo.ParentDataSource, relatedEntityPath);

            return type;
        }

        // Get the correct derived type
        internal static FormulaType Build(DType type)
        {
            if (type.IsExpandEntity)
            {
                var expandedType = GetExpandedEntityType(type, string.Empty);
                return Build(expandedType);
            }

            switch (type.Kind)
            {
                case DKind.ObjNull: return Blank;
                case DKind.Record:
                    return new KnownRecordType(type);
                case DKind.Table:
                    return new TableType(type);
                case DKind.Number: return Number;
                case DKind.Decimal: return Decimal;
                case DKind.String: return String;
                case DKind.Boolean: return Boolean;
                case DKind.Currency: return Number; // TODO: validate
                case DKind.Hyperlink: return Hyperlink;
                case DKind.Color: return Color;
                case DKind.Guid: return Guid;

                case DKind.Time: return Time;
                case DKind.Date: return Date;
                case DKind.DateTime: return DateTime;
                case DKind.DateTimeNoTimeZone: return DateTimeNoTimeZone;

                case DKind.OptionSetValue:
                    
                    // In all non-test cases, this option set info must be present
                    // For some existing tests, it isn't available. Once that's resolved, this should be cleaned up
                    return type.OptionSetInfo != null ? new OptionSetValueType(type.OptionSetInfo) : OptionSetValue;

                // This isn't quite right, but once we're in the IR, an option set acts more like a record with optionsetvalue fields. 
                case DKind.OptionSet:
                    return new KnownRecordType(DType.CreateRecord(type.GetAllNames(DPath.Root)));

                case DKind.UntypedObject:
                    return UntypedObject;

                case DKind.Unknown:
                    return Unknown;

                case DKind.Error:
                    return BindingError;
                    
                case DKind.LazyRecord:
                    if (type.LazyTypeProvider.BackingFormulaType is RecordType record)
                    {
                        // For Build calls, if the type is actually defined by a derived FormulaType, we return the derived instance.
                        return record;
                    }

                    return new KnownRecordType(type);
                    
                case DKind.LazyTable:
                    if (type.LazyTypeProvider.BackingFormulaType is TableType table)
                    {
                        // For Build calls, if the type is actually defined by a derived FormulaType, we return the derived instance.
                        return table;
                    }

                    return new TableType(type);

                case DKind.Deferred:
                    return Deferred;

                case DKind.Void: 
                    return Void;

                case DKind.Blob:
                    return Blob;

                default:
                    return new UnsupportedType(type);
            }
        }

        #region Equality

        // Aggregate Types (records, tables) can be complex.  
        // Override op= like system.type does. 
        public static bool operator ==(FormulaType a, FormulaType b)
        {
            // Use object.ReferenceEquals to avoid recursion.
            if (ReferenceEquals(a, null))
            {
                return ReferenceEquals(b, null);
            }

            return a.Equals(b);
        }

        public static bool operator !=(FormulaType a, FormulaType b) => !(a == b);

        public override bool Equals(object other)
        {
            if (other is FormulaType t)
            {
                return _type.Equals(t._type);
            }

            return false;
        }

        public override int GetHashCode()
        {
            return _type.GetHashCode();
        }

        #endregion // Equality

        public abstract void Visit(ITypeVisitor vistor);

        internal virtual void DefaultExpressionValue(StringBuilder sb)
        {
            throw new NotSupportedException($"{GetType().FullName} doesn't implement DefaultExpressionValue.");
        }

        internal string DefaultExpressionValue()
        {
            var sb = new StringBuilder();

            DefaultExpressionValue(sb);

            return sb.ToString();
        }
    }
}
