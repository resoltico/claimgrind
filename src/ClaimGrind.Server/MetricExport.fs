namespace ClaimGrind.Server

open System
open System.Diagnostics.Metrics
open System.Collections.Generic
open System.Globalization
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Channels
open System.Threading.Tasks
open ClaimGrind.Application
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting

/// A private StatsD transport for the ClaimGrind meter. Application threads only offer samples.
type internal MetricExport(host: string, ?port: int, ?snapshotInterval: TimeSpan) =
    inherit BackgroundService()

    let queue =
        Channel.CreateBounded<string>(
            BoundedChannelOptions(256, SingleReader = true, FullMode = BoundedChannelFullMode.Wait)
        )

    let port = defaultArg port 8125
    let snapshotInterval = defaultArg snapshotInterval (TimeSpan.FromSeconds 5.)
    let mutable dropped = 0L

    let offer (sample: string) =
        if not (queue.Writer.TryWrite sample) then
            Interlocked.Increment(&dropped) |> ignore

    let appendTags (sample: StringBuilder) (tags: ReadOnlySpan<KeyValuePair<string, obj | null>>) =
        let mutable first = true

        for tag in tags do
            match tag.Value with
            | :? string as value when
                value.Length <= 80
                && (value
                    |> Seq.forall (fun ch ->
                        Char.IsAsciiLetterOrDigit ch || ch = '.' || ch = '_' || ch = '-'))
                ->
                sample.Append(if first then "|#" else ",").Append(tag.Key).Append(':').Append(value)
                |> ignore

                first <- false
            | _ -> ()

    override _.ExecuteAsync token =
        task {
            use meter = new MeterListener()
            use socket = new UdpClient()

            meter.InstrumentPublished <-
                Action<Instrument, MeterListener>(fun instrument listener ->
                    if obj.ReferenceEquals(instrument.Meter, Service.metrics) then
                        match instrument with
                        | :? Counter<int64>
                        | :? ObservableGauge<int64>
                        | :? Histogram<double> -> listener.EnableMeasurementEvents instrument
                        | _ -> ())

            meter.SetMeasurementEventCallback<int64>(fun instrument value tags _ ->
                let sample = StringBuilder(instrument.Name)

                sample
                    .Append(':')
                    .Append(value.ToString(CultureInfo.InvariantCulture))
                    .Append(if instrument :? ObservableGauge<int64> then "|g" else "|c")
                |> ignore

                appendTags sample tags
                offer (sample.ToString()))

            meter.SetMeasurementEventCallback<double>(fun instrument value tags _ ->
                let sample = StringBuilder(instrument.Name)

                sample
                    .Append(':')
                    .Append((value * 1000.).ToString(CultureInfo.InvariantCulture))
                    .Append("|ms")
                |> ignore

                appendTags sample tags
                offer (sample.ToString()))

            meter.Start()

            let send sample =
                task {
                    try
                        let bytes = Encoding.UTF8.GetBytes(sample: string)
                        let! _ = socket.SendAsync(ReadOnlyMemory bytes, host, port, token)
                        return ()
                    with :? SocketException ->
                        Interlocked.Increment(&dropped) |> ignore
                }

            use snapshots = CancellationTokenSource.CreateLinkedTokenSource token

            let observe =
                task {
                    try
                        use timer = new PeriodicTimer(snapshotInterval)
                        let mutable running = true

                        while running do
                            meter.RecordObservableInstruments()
                            let! tick = timer.WaitForNextTickAsync snapshots.Token
                            running <- tick
                    with :? OperationCanceledException when snapshots.IsCancellationRequested ->
                        ()
                }

            try
                try
                    while not token.IsCancellationRequested do
                        let! sample = queue.Reader.ReadAsync token
                        let lost = Interlocked.Exchange(&dropped, 0L)

                        if lost > 0L then
                            try
                                Console.Error.WriteLine(
                                    $"{{\"kind\":\"metric_export_drop\",\"count\":{lost}}}"
                                )
                            with _ ->
                                ()

                        do! send sample
                with :? OperationCanceledException when token.IsCancellationRequested ->
                    ()
            finally
                snapshots.Cancel()

            do! observe
        }

module internal MetricExport =
    let configure (services: IServiceCollection) =
        match
            Environment.GetEnvironmentVariable "CLAIMGRIND_METRICS_STATSD_HOST"
            |> Option.ofObj
        with
        | None -> ()
        | Some host ->
            if Uri.CheckHostName(host) = UriHostNameType.Unknown then
                invalidOp "CLAIMGRIND_METRICS_STATSD_HOST must name a private collector host."

            services.AddHostedService<MetricExport>(fun _ -> new MetricExport(host))
            |> ignore
