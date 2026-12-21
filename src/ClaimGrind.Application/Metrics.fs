namespace ClaimGrind.Application


open System
open System.Diagnostics.Metrics

/// The application meter is shared with hosting instruments; no identity or business data is tagged.
module internal ApplicationMetrics =
    let meter = new Meter("ClaimGrind")

    let private append =
        meter.CreateHistogram<double>("claimgrind.ledger.append.duration", "s")

    let private headWait =
        meter.CreateHistogram<double>("claimgrind.ledger.head_wait.duration", "s")

    let private record (instrument: Histogram<double>) (elapsed: TimeSpan) =
        // An in-process diagnostic listener must not change transaction or delivery outcomes.
        try
            instrument.Record elapsed.TotalSeconds
        with _ ->
            ()

    // Negative until a process has opened a witness, so processes without one publish no sample.
    let mutable private witness = -1L

    let private _witnessAvailable =
        meter.CreateObservableGauge<int64>(
            "claimgrind.witness.available",
            Func<Collections.Generic.IEnumerable<Measurement<int64>>>(fun () ->
                match Threading.Volatile.Read &witness with
                | value when value < 0L -> Seq.empty
                | value -> Seq.singleton (Measurement value))
        )

    let witnessAvailable available =
        Threading.Volatile.Write(&witness, (if available then 1L else 0L))

    let appended elapsed = record append elapsed
    let waited elapsed = record headWait elapsed
