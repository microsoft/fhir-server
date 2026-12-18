// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Globalization;
using System.Text.Json;

namespace Microsoft.Health.Fhir.SqlServer.Features.Search
{
    /// <summary>
    /// Represents the search continuation token.
    /// </summary>
    public class ContinuationToken
    {
        // the token is an array.
        private object[] _tokens;
        private static readonly JsonSerializerOptions Options = new JsonSerializerOptions() { Converters = { new SearchContinuationTokenConverter() } };

        public ContinuationToken(object[] tokens)
        {
            _tokens = tokens;
        }

        public long ResourceSurrogateId
        {
            get
            {
                return (long)_tokens[^1];
            }

            set
            {
                _tokens[^1] = value;
            }
        }

        public short? ResourceTypeId
        {
            get
            {
                if (_tokens.Length < 2)
                {
                    return null;
                }

                return _tokens[^2] switch
                {
                    short s => s,
                    long l => (short)l, // deserialization from JSON creates longs
                    _ => null,
                };
            }

            set
            {
                _tokens[^2] = value;
            }
        }

        // Currently only a single sort is implemented
        public string SortValue
        {
            get
            {
                return _tokens.Length > 1 ? _tokens[0] as string : null;
            }
        }

        public string ToJson()
        {
            return JsonSerializer.Serialize(_tokens);
        }

        public override string ToString()
        {
            return ToJson();
        }

        public static ContinuationToken FromString(string json)
        {
            if (json == null)
            {
                return null;
            }

            if (long.TryParse(json, NumberStyles.None, CultureInfo.InvariantCulture, out var sid))
            {
                return new ContinuationToken(new object[] { sid });
            }

            try
            {
                object[] result = JsonSerializer.Deserialize<object[]>(json, Options);
                var token = new ContinuationToken(result);
                token.Validate();
                return token;
            }
            catch (JsonException)
            {
                return null;
            }
            catch (NotSupportedException)
            {
                return null;
            }
            catch (InvalidOperationException)
            {
                return null;
            }
            catch (ArgumentException)
            {
                return null;
            }
        }

        /// <summary>
        /// Validates a client-supplied search continuation token.
        /// Accepted shapes are [surrogateId], [sortOrType, surrogateId], and [sort, resourceTypeId, surrogateId].
        /// The last element is a non-negative integer. A resource type id is an integer. A sort value is a string or null.
        /// Not called from the constructor: a history search can still issue a one-element sort value, and rejecting that while building the page would turn a successful response into a 500.
        /// </summary>
        private void Validate()
        {
            if (_tokens == null || _tokens.Length is < 1 or > 3 || !IsNonNegativeInteger(_tokens[^1]))
            {
                throw new ArgumentException("The continuation token is not valid.");
            }

            if (_tokens.Length == 2 && _tokens[0] is not null and not string && !IsInteger(_tokens[0]))
            {
                throw new ArgumentException("The continuation token is not valid.");
            }

            if (_tokens.Length == 3 && (_tokens[0] is not null and not string || !IsInteger(_tokens[1])))
            {
                throw new ArgumentException("The continuation token is not valid.");
            }
        }

        private static bool IsNonNegativeInteger(object value)
        {
            return value switch
            {
                long number => number >= 0,
                int number => number >= 0,
                short number => number >= 0,
                _ => false,
            };
        }

        private static bool IsInteger(object value)
        {
            return value is long or int or short;
        }

        /// <summary>
        /// Search tokens do not contain objects. The shared converter turns a JSON object into a string, which would then pass as a sort value.
        /// </summary>
        private sealed class SearchContinuationTokenConverter : ContinuationTokenConverter
        {
            public override object Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
            {
                if (reader.TokenType == JsonTokenType.StartObject)
                {
                    throw new NotSupportedException();
                }

                return base.Read(ref reader, typeToConvert, options);
            }
        }
    }
}
