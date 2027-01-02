// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System;
using System.Collections.Generic;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Search.Verification;

internal sealed record FhirFixture(
    string Type,
    string Id,
    int Day,
    string Code = null,
    string Name = null,
    string Gender = null,
    string Subject = null,
    string Encounter = null,
    string Performer = null,
    string DerivedFrom = null,
    string ExternalBase = null,
    decimal? Number = null,
    decimal? Quantity = null,
    string Uri = null,
    bool History = false,
    bool Deleted = false,
    bool Invisible = false,
    int Version = 1)
{
    internal const string Patient = "Patient";
    internal const string Observation = "Observation";
    internal const string EncounterType = "Encounter";
    internal const string Report = "DiagnosticReport";
    internal static readonly string[] Types = [Patient, Observation, EncounterType, Report];
    internal static readonly string Overflow = new string('a', 256) + "tail";

    internal (int Start, int End)[] Dates { get; init; } = [];

    internal DateTimeOffset Updated => At(Day);

    internal long Sid => Updated.UtcTicks << 3;

    internal static DateTimeOffset At(int day) => DateTimeOffset.UnixEpoch.AddDays(day);

    internal static short TypeId(string type) => checked((short)(Array.IndexOf(Types, type) + 1));

    internal static List<FhirFixture> Generate(int seed)
    {
        var random = new Random(seed);
        List<FhirFixture> records =
        [
            new(Patient, "p1", 1, Name: "Alice", Gender: "female"),
            new(Patient, "p2", 3, Name: "ALBERT", Gender: "male"),
            new(Patient, "p3", 5, Name: Overflow),
            new(Patient, "p4", 7),
            new(Patient, "p5", 9, Name: "Alice", Gender: "female"),
            new(Patient, "shared-1", 24, Name: "sentinelSortValue", Gender: "male"),
            new(Patient, "p6", 25, Name: "Zelda"),
            new(Observation, "old", 2, History: true),
            new(Observation, "gone", 4, History: true, Invisible: true),
            new(Observation, "gone", 6, Deleted: true, Invisible: true, Version: 2),
            new(Observation, "removed", 8, Deleted: true),
            new(Observation, "previously-removed", 26, History: true, Deleted: true),
            new(Observation, "old", 10, "red", Subject: "p1", Number: 4, Quantity: 1, Version: 2) { Dates = [(1, 2), (9, 10)] },
            new(Observation, "o2", 11, "blue", Subject: "p1", Performer: "p2", DerivedFrom: "o3", Number: 6, Quantity: 5) { Dates = [(2, 8)] },
            new(Observation, "o3", 12, "red", Subject: "p2", Number: 8, Quantity: 3) { Dates = [(2, 2)] },
            new(Observation, "o4", 13, Subject: "p3"),
            new(Observation, "o5", 14, "red", Subject: "p1", ExternalBase: "https://other.example"),
            new(Observation, "o6", 15, "red", Subject: "p1") { Dates = [(5, 5)] },
            new(Observation, "o7", 27, Subject: "shared-1", Performer: "p5"),
            new(Observation, "o8", 28, Subject: "p4", Encounter: "shared-1"),
            new(Observation, "o9", 29, Subject: "p4"),
            new(Observation, "o10", 30, Subject: "p6"),
            new(EncounterType, "e1", 16, Subject: "p1"),
            new(EncounterType, "e2", 17, Subject: "p2"),
            new(EncounterType, "shared-1", 31, Subject: "p1"),
            new(Report, "r1", 18, "red", Encounter: "e1", Uri: "urn:one"),
            new(Report, "r2", 19, "blue", Encounter: "e2", Uri: "urn:two"),
        ];
        for (int i = 0; i < 4; i++)
        {
            int start = random.Next(1, 10);
            string code = random.Next(3) switch { 0 => null, 1 => "red", _ => "blue" };
            records.Add(new(Observation, $"extra{i}", 20 + i, code, Subject: $"p{random.Next(1, 5)}", Number: random.Next(10), Quantity: random.Next(10))
            {
                Dates = random.Next(2) == 0 ? [] : [(start, start + random.Next(4))],
            });
        }

        var shuffled = records.ToArray();
        random.Shuffle(shuffled);
        return [.. shuffled];
    }
}
