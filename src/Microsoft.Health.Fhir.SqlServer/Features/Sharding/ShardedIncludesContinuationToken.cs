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
    /// The <c>$includes</c> continuation token of a sharded search. <c>$includes</c> first reads the remaining included
    /// resources of each shard's own includes, then the included resources on other shards than their matches.
    /// </summary>
    /// <remarks>
    /// The second phase needs the page's matches, so the token names the match page of each shard (its continuation token and
    /// match count), and the position in the enumeration of included resources on other shards.
    /// </remarks>
    internal sealed class ShardedIncludesContinuationToken
    {
        private static readonly JsonSerializerOptions SerializerOptions = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        public ShardedIncludesContinuationToken(
            int mapVersion,
            IReadOnlyList<ShardedContinuationToken.ShardToken> shards,
            IReadOnlyList<MatchPage> matches,
            CompletionCursor completion,
            bool full = false)
        {
            MapVersion = mapVersion;
            Shards = shards ?? Array.Empty<ShardedContinuationToken.ShardToken>();
            Matches = matches ?? Array.Empty<MatchPage>();
            Completion = completion;
            Full = full && completion != null;
        }

        /// <summary>
        /// Gets the version of the shard map the token was issued under.
        /// </summary>
        public int MapVersion { get; }

        /// <summary>
        /// Gets the includes continuation tokens of the shards that have more of their own included resources, in query order.
        /// </summary>
        public IReadOnlyList<ShardedContinuationToken.ShardToken> Shards { get; }

        /// <summary>
        /// Gets the match page of each shard that had matches on the page.
        /// </summary>
        public IReadOnlyList<MatchPage> Matches { get; }

        /// <summary>
        /// Gets the position in the included resources on other shards than their matches, or <c>null</c> when there are none left.
        /// </summary>
        public CompletionCursor Completion { get; }

        /// <summary>
        /// Gets a value indicating whether the shards searched without their own includes, so the enumeration holds every included
        /// resource of the page, including those on the shards of the matches that include them.
        /// </summary>
        public bool Full { get; }

        public string ToJson()
            => JsonSerializer.Serialize(
                new Payload
                {
                    V = MapVersion,
                    C = Shards.Select(s => new ShardPayload { I = s.ShardId, T = s.Token }).ToList(),
                    R = Completion == null ? null : Matches.Select(m => new MatchPayload { I = m.ShardId, T = m.Token, N = m.Count }).ToList(),
                    P = Completion == null
                        ? null
                        : new CursorPayload
                        {
                            K = Completion.Include,
                            S = Completion.Step,
                            T = Completion.Token,
                            Q = Completion.Shards?.Select(s => new ShardPayload { I = s.ShardId, T = s.Token }).ToList(),
                        },
                    F = Full ? true : null,
                },
                SerializerOptions);

        /// <summary>
        /// Parses a token. A token that has only shard includes tokens has the shape of a <see cref="ShardedContinuationToken"/>.
        /// </summary>
        /// <param name="json">The token.</param>
        /// <param name="token">The parsed token.</param>
        /// <returns><c>false</c> when the token isn't a sharded includes continuation token.</returns>
        public static bool TryParse(string json, out ShardedIncludesContinuationToken token)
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

            if (payload == null)
            {
                return false;
            }

            List<ShardPayload> shards = payload.C ?? new List<ShardPayload>();
            List<MatchPayload> matches = payload.R ?? new List<MatchPayload>();
            if (shards.Any(c => c == null) || shards.Select(c => c.I).Distinct().Count() != shards.Count
                || matches.Any(m => m == null || m.N <= 0) || matches.Select(m => m.I).Distinct().Count() != matches.Count)
            {
                return false;
            }

            if (payload.P == null ? shards.Count == 0 : payload.P.K < 0 || payload.P.S < 0 || matches.Count == 0)
            {
                return false;
            }

            List<ShardPayload> positions = payload.P?.Q;
            if (positions != null && (positions.Count == 0 || positions.Any(q => q == null) || positions.Select(q => q.I).Distinct().Count() != positions.Count))
            {
                return false;
            }

            CompletionCursor completion = payload.P == null
                ? null
                : new CompletionCursor(payload.P.K, payload.P.S, payload.P.T, positions?.Select(q => new ShardedContinuationToken.ShardToken(q.I, q.T)).ToList());
            token = new ShardedIncludesContinuationToken(
                payload.V,
                shards.Select(c => new ShardedContinuationToken.ShardToken(c.I, c.T)).ToList(),
                matches.Select(m => new MatchPage(m.I, m.T, m.N)).ToList(),
                completion,
                payload.F == true);
            return true;
        }

        /// <summary>
        /// The matches of a shard on the page: the shard's continuation token for the page, and the number of its matches.
        /// </summary>
        internal readonly record struct MatchPage(short ShardId, string Token, int Count);

        /// <summary>
        /// A position in the included resources on other shards than their matches: the include, the step within it (a shard,
        /// or a shard and referenced type), and the step's position (a continuation token or an offset). A reverse include read
        /// from its routed shards in parallel instead has <paramref name="Shards"/>: the position of each shard it has left to
        /// read, with a <c>null</c> token for a shard not read yet.
        /// </summary>
        internal sealed record CompletionCursor(int Include, int Step, string Token, IReadOnlyList<ShardedContinuationToken.ShardToken> Shards = null)
        {
            public static CompletionCursor Start { get; } = new(0, 0, null);

            public bool Equals(CompletionCursor other)
                => other != null
                    && Include == other.Include
                    && Step == other.Step
                    && string.Equals(Token, other.Token, StringComparison.Ordinal)
                    && (Shards == null ? other.Shards == null : other.Shards != null && Shards.SequenceEqual(other.Shards));

            public override int GetHashCode() => HashCode.Combine(Include, Step, Token, Shards?.Count);
        }

        private sealed class Payload
        {
            [JsonPropertyName("v")]
            public int V { get; set; }

            [JsonPropertyName("c")]
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Deserialized by System.Text.Json.")]
            public List<ShardPayload> C { get; set; }

            [JsonPropertyName("r")]
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Deserialized by System.Text.Json.")]
            public List<MatchPayload> R { get; set; }

            [JsonPropertyName("p")]
            public CursorPayload P { get; set; }

            [JsonPropertyName("f")]
            public bool? F { get; set; }
        }

        private sealed class ShardPayload
        {
            [JsonPropertyName("i")]
            public short I { get; set; }

            [JsonPropertyName("t")]
            public string T { get; set; }
        }

        private sealed class MatchPayload
        {
            [JsonPropertyName("i")]
            public short I { get; set; }

            [JsonPropertyName("t")]
            public string T { get; set; }

            [JsonPropertyName("n")]
            public int N { get; set; }
        }

        private sealed class CursorPayload
        {
            [JsonPropertyName("k")]
            public int K { get; set; }

            [JsonPropertyName("s")]
            public int S { get; set; }

            [JsonPropertyName("t")]
            public string T { get; set; }

            [JsonPropertyName("q")]
            [System.Diagnostics.CodeAnalysis.SuppressMessage("Usage", "CA2227:Collection properties should be read only", Justification = "Deserialized by System.Text.Json.")]
            public List<ShardPayload> Q { get; set; }
        }
    }
}
