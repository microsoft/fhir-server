// -------------------------------------------------------------------------------------------------
// Copyright (c) Microsoft Corporation. All rights reserved.
// Licensed under the MIT License (MIT). See LICENSE in the repo root for license information.
// -------------------------------------------------------------------------------------------------

using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.Metrics;

namespace Microsoft.Health.Fhir.SqlServer.UnitTests.Features.Sharding
{
    /// <summary>
    /// An <see cref="IMeterFactory"/> that sums the measurements of the meters it creates, by instrument name.
    /// </summary>
    internal sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = new();
        private readonly ConcurrentDictionary<string, double> _sums = new();
        private readonly ConcurrentDictionary<string, double> _last = new();
        private readonly MeterListener _listener = new();

        public TestMeterFactory()
        {
            _listener.InstrumentPublished = (instrument, listener) =>
            {
                if (_meters.Contains(instrument.Meter))
                {
                    listener.EnableMeasurementEvents(instrument);
                }
            };
            _listener.SetMeasurementEventCallback<long>((instrument, value, tags, state) => Record(instrument.Name, value));
            _listener.SetMeasurementEventCallback<int>((instrument, value, tags, state) => Record(instrument.Name, value));
            _listener.SetMeasurementEventCallback<double>((instrument, value, tags, state) => Record(instrument.Name, value));
            _listener.Start();
        }

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        /// <summary>
        /// Gets the sum of the measurements of a counter or histogram.
        /// </summary>
        public double GetSum(string name) => _sums.GetValueOrDefault(name);

        /// <summary>
        /// Gets the current value of an observable gauge.
        /// </summary>
        public double Observe(string name)
        {
            _last.TryRemove(name, out _);
            _listener.RecordObservableInstruments();
            return _last.GetValueOrDefault(name);
        }

        public void Dispose()
        {
            _listener.Dispose();
            foreach (Meter meter in _meters)
            {
                meter.Dispose();
            }
        }

        private void Record(string name, double value)
        {
            _sums.AddOrUpdate(name, value, (_, sum) => sum + value);
            _last[name] = value;
        }
    }
}
