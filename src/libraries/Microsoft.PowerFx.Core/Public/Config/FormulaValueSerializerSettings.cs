// Copyright (c) Microsoft Corporation.
// Licensed under the MIT license.

using System;
using System.Collections.Generic;
using System.Text;

namespace Microsoft.PowerFx
{
    /// <summary>
    /// Provide settings to FormulaValues in order to serialize values in different situations.
    /// </summary>
    public class FormulaValueSerializerSettings
    {
        /// <summary>
        /// Provides a human-friendly representation of a FormulaValue value.
        /// </summary>
        /// <remarks>
        /// Compact output can omit type information and may not be sufficient to restore
        /// the original value. Leave this false when serializing values for restoration.
        /// </remarks>
        public bool UseCompactRepresentation { get; set; }
    }
}
