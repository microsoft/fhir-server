// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.Health.Fhir.SqlServer.Features.Sharding
{
    /// <summary>
    /// The continuation token of a sharded search: the shard map version and the token of each shard that has more results.
    /// The same shape carries the includes continuation tokens of the shards for <c>$includes</c>.
    /// </summary>
    internal sealed class ShardedContinuationToken
    {
        private static readonly JsonSerializerOptions SerializerOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

        public ShardedContinuationToken(int mapVersion, IReadOnlyList<ShardToken> shards)
        {
            MapVersion = mapVersion;
            Shards = shards ?? Array.Empty<ShardToken>();
        }

        /// <summary>
        /// Gets the version of the shard map the token was issued under.
        /// </summary>
        public int MapVersion { get; }

        /// <summary>
        /// Gets the shards that have more results, in query order.
        /// </summary>
        public IReadOnlyList<ShardToken> Shards { get; }

        public string ToJson()
            => JsonSerializer.Serialize(new Payload { V = MapVersion, C = Shards.Select(s => new ShardPayload { I = s.ShardId, T = s.Token }).ToList() }, SerializerOptions);

        /// <summary>
        /// Parses a token.
        /// </summary>
        /// <param name="json">The token.</param>
        /// <param name="token">The parsed token.</param>
        /// <returns><c>false</c> when the token isn't a sharded continuation token.</returns>
        public static bool TryParse(string json, out ShardedContinuationToken token)
        {
            token = null;
            if (string.IsNullOrWhiteSpace(json))
            {
                return false;
            }

            Payload payload;
            try
            {
                payload = JsonSerializer.Deserialize<Payload>(json, SerializerOptions);
            }
            catch (JsonException)
            {
                return false;
            }

            if (payload?.C == null || payload.C.Count == 0 || payload.C.Any(c => c == null) || payload.C.Select(c => c.I).Distinct().Count() != payload.C.Count)
            {
                return false;
            }

            token = new ShardedContinuationToken(payload.V, payload.C.Select(c => new ShardToken(c.I, c.T)).ToList());
            return true;
        }

        /// <summary>
        /// The token of one shard. A <c>null</c> token means the shard starts from its first page.
        /// </summary>
        internal readonly record struct ShardToken(short ShardId, string Token);

        private sealed class Payload
        {
            [JsonPropertyName("v")]
            public int V { get; set; }

            [JsonPropertyName("c")]
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Deserialized by System.Text.Json.")]
            public List<ShardPayload> C { get; set; }
        }

        private sealed class ShardPayload
        {
            [JsonPropertyName("i")]
            public short I { get; set; }

            [JsonPropertyName("t")]
            public string T { get; set; }
        }
    }
}
