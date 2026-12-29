namespace ClaimGrind.Server

open System
open System.Diagnostics
open System.Collections.Generic
open ClaimGrind.Application
open System.Threading
open System.Threading.RateLimiting
open ClaimGrind.Domain

/// Per-process resource policy. Queued writers cannot consume every ingress slot.
module internal AdmissionPolicy =
    let ingress = 256
    /// One client's share of ingress, so a single host cannot hold every slot. Clients behind one
    /// address, such as a proxy or a NAT, share it.
    let perClient = 32
    /// How long the front lets a refused request go on sending its body after the reply.
    let refusedBodyWait = TimeSpan.FromSeconds 2.
    /// Such requests in the process, and from one client or principal. Each holds an ingress slot, so
    /// without a bound of their own a few of them could fill every slot with refusals.
    let refusedBodies = 32
    let refusedBodiesPerOwner = 4
    let inFlightPerPrincipal = 16
    let cookieAuthentication = 2
    let authenticationQueueWait = TimeSpan.FromSeconds 2.
    let bearerAuthentication = 2
    let interactiveAuthentication = 2
    let sessions = 4
    /// Sign-outs that the provider reports take turns, because each orders itself against sign-ins.
    /// Only a proven message waits, for less than the 5 seconds that Keycloak waits for its answer.
    let providerSignOuts = 1
    let queuedProviderSignOuts = 64
    let providerSignOutWait = TimeSpan.FromSeconds 3.

    /// Messages that name a signing key nobody knows and wait for the provider's keys.
    let unknownSignOutKeys = 8

    /// How long such a message waits for an answer that the provider gives after the message came: the
    /// pause between two questions, one that is still running, and its own. Keycloak has given up by
    /// then, but what its message said still holds. With the wait for the store it stays below the
    /// front's `relayDeadline` and the example edge's `proxy_read_timeout`.
    let signOutKeyWait = TimeSpan.FromSeconds 14.
    let signOutMessageBytes = 16 * 1024
    let primaryObservation = 1
    let housekeeping = 1
    /// The writer's one ledger-anchor flight reads the primary's head.
    let ledgerAnchor = 1
    let digest = 1
    let maximumCorePermits = 4
    let attachmentTransfers = 2
    let csvDeliveries = 2
    let attachmentTransferDeadline = TimeSpan.FromSeconds 180.

    /// The front's bound on one relayed exchange. It exceeds every writer deadline, so the
    /// writer's own outcome arrives first; reaching it means the writer stalled.
    let relayDeadline = attachmentTransferDeadline + TimeSpan.FromSeconds 30.

    let maximumQueuedWriters = 8
    let principalWriteQueue = 4
    let principalWriteQueueWait = TimeSpan.FromSeconds 2.

    let maximumPartitions = ingress

    /// The supported upload rate for one principal is one full case per hour: the per-case
    /// retained attachment limit. Each principal's upload budget is ten times that, and holds one
    /// full case plus one maximum file at once.
    let uploadBytesPerHour = 10L * ClaimGrind.Domain.AttachmentLimits.RetainedBytes

    let uploadBurstBytes =
        ClaimGrind.Domain.AttachmentLimits.RetainedBytes
        + int64 ClaimGrind.Domain.AttachmentLimits.FileBytes

    /// Stored and logged bytes grow with a change's request bytes, many times over, so changes have
    /// a budget of their own. Any change to a case rewrites the search index of all its text, so a
    /// small change costs a minimum that leaves it no cheaper way to grow the log than large ones.
    let changeBytesPerHour = 64L * 1024L * 1024L

    let changeBurstBytes = 8L * 1024L * 1024L
    let minimumChangeBytes = 8192L

    // The witness observes its own pool. This count covers primary work only.
    let minimumPoolCapacity permits =
        2 * permits
        + sessions
        + providerSignOuts
        + primaryObservation
        + housekeeping
        + ledgerAnchor

/// Capacity rejection before an action must not be mistaken for an invalid or expired ticket.
type internal AdmissionRejectedException() =
    inherit Exception("Authentication storage admission is busy.")

type internal RuntimeStoppingException() =
    inherit Exception("The runtime has closed admission.")

/// No action callback has started when a workload permit cannot be acquired.
type internal WorkloadAdmissionRejectedException() =
    inherit Exception("Storage workload admission is busy.")

[<RequireQualifiedAccess>]
type internal RequestWorkload =
    | Read
    | Write

[<RequireQualifiedAccess>]
type internal AdmissionGate =
    | Ingress
    | Client
    | PrincipalRequest
    | Cookie
    | Bearer
    | Interactive
    | Read
    | Write
    | CsvDelivery
    | AttachmentTransfer
    | SessionStore
    | ProviderSignOut
    | SignOutKeys

module internal AdmissionLease =
    let once release =
        let mutable disposed = 0

        { new IDisposable with
            member _.Dispose() =
                if Interlocked.Exchange(&disposed, 1) = 0 then
                    release ()
        }

    let limiter permits queued =
        new ConcurrencyLimiter(
            ConcurrencyLimiterOptions(
                PermitLimit = permits,
                QueueLimit = queued,
                QueueProcessingOrder = QueueProcessingOrder.OldestFirst
            )
        )

    let private wait =
        Service.metrics.CreateHistogram<double>("claimgrind.admission.wait.duration", "s")

    let private started =
        Service.metrics.CreateCounter<int64>("claimgrind.admission.started")

    let private finished =
        Service.metrics.CreateCounter<int64>("claimgrind.admission.finished")

    let private gates =
        [
            AdmissionGate.Ingress, "ingress"
            AdmissionGate.Client, "client"
            AdmissionGate.PrincipalRequest, "principal_request"
            AdmissionGate.Cookie, "cookie"
            AdmissionGate.Bearer, "bearer"
            AdmissionGate.Interactive, "interactive"
            AdmissionGate.Read, "read"
            AdmissionGate.Write, "write"
            AdmissionGate.CsvDelivery, "csv_delivery"
            AdmissionGate.AttachmentTransfer, "attachment_transfer"
            AdmissionGate.SessionStore, "session_store"
            AdmissionGate.ProviderSignOut, "provider_sign_out"
            AdmissionGate.SignOutKeys, "sign_out_keys"
        ]
        |> Seq.mapi (fun index (gate, name) ->
            gate, (index, KeyValuePair<string, obj>("gate", name)))
        |> Map.ofSeq

    let private activity = Array.zeroCreate<int64> gates.Count
    let private tag gate = snd gates[gate]

    let private _active =
        let snapshot () =
            gates
            |> Map.toSeq
            |> Seq.map (fun (_, (index, labels)) ->
                System.Diagnostics.Metrics.Measurement<int64>(
                    Volatile.Read(&activity[index]),
                    labels
                ))

        Service.metrics.CreateObservableGauge<int64>(
            "claimgrind.admission.active",
            Func<IEnumerable<System.Diagnostics.Metrics.Measurement<int64>>>(snapshot)
        )

    let private measure action =
        try
            action ()
        with _ ->
            ()

    let observeWait workload =
        let start = Stopwatch.GetTimestamp()

        once (fun () ->
            measure (fun () ->
                wait.Record(Stopwatch.GetElapsedTime(start).TotalSeconds, tag workload)))

    let observeWork gate =
        let index, labels = gates[gate]
        Interlocked.Increment(&activity[index]) |> ignore
        measure (fun () -> started.Add(1L, labels))

        once (fun () ->
            Interlocked.Decrement(&activity[index]) |> ignore
            measure (fun () -> finished.Add(1L, labels)))

/// What the front requires of a client's connection, before any request reaches the core.
module internal FrontLimits =
    let headersTimeout = TimeSpan.FromSeconds 10.

    /// A request body slower than this, after its grace period, is abandoned. The writer bounds a
    /// whole request body separately: 10 seconds for a JSON request.
    let bodyDataRate =
        Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(1024., TimeSpan.FromSeconds 5.)

/// The client a request is counted against: its IPv4 address, or its IPv6 /64, which one host
/// usually holds whole. A request without an address counts against one shared partition.
module internal ClientAddress =
    let partition (address: System.Net.IPAddress | null) =
        match Option.ofObj address with
        | None -> "none"
        | Some address ->
            let address =
                if address.IsIPv4MappedToIPv6 then
                    address.MapToIPv4()
                else
                    address

            if address.AddressFamily = System.Net.Sockets.AddressFamily.InterNetwork then
                address.ToString()
            else
                Convert.ToHexStringLower(address.GetAddressBytes(), 0, 8) + "/64"

/// Requests from one client own a slot from ingress through response completion.
type internal ClientRequests() =
    let sync = obj ()
    let mutable counts: Map<string, int> = Map.empty

    member _.TryAcquire(client: string) =
        use _wait = AdmissionLease.observeWait AdmissionGate.Client

        let accepted =
            lock sync (fun () ->
                let count = Map.tryFind client counts |> Option.defaultValue 0

                if count = AdmissionPolicy.perClient then
                    false
                else
                    counts <- Map.add client (count + 1) counts
                    true)

        if accepted then
            let active = AdmissionLease.observeWork AdmissionGate.Client

            Some(
                AdmissionLease.once (fun () ->
                    lock sync (fun () ->
                        match counts[client] with
                        | 1 -> counts <- Map.remove client counts
                        | count -> counts <- Map.add client (count - 1) counts)

                    active.Dispose())
            )
        else
            None

    /// Clients holding at least one slot.
    member _.Clients = lock sync (fun () -> counts.Count)

/// Refused requests whose body is still received, within a bound of their own. The front counts them by
/// client, and the writer by principal.
type internal RefusedBodies<'Owner when 'Owner: comparison>() =
    let sync = obj ()
    let mutable counts: Map<'Owner, int> = Map.empty

    member _.TryAcquire(owner: 'Owner) =
        let accepted =
            lock sync (fun () ->
                let count = Map.tryFind owner counts |> Option.defaultValue 0

                if
                    count = AdmissionPolicy.refusedBodiesPerOwner
                    || (counts |> Map.fold (fun total _ held -> total + held) 0) =
                        AdmissionPolicy.refusedBodies
                then
                    false
                else
                    counts <- Map.add owner (count + 1) counts
                    true)

        if accepted then
            Some(
                AdmissionLease.once (fun () ->
                    lock sync (fun () ->
                        match counts[owner] with
                        | 1 -> counts <- Map.remove owner counts
                        | count -> counts <- Map.add owner (count - 1) counts))
            )
        else
            None

/// Authenticated requests own a slot from admission through response completion.
type internal InFlightRequests() =
    let sync = obj ()
    let mutable counts: Map<PrincipalKey, int> = Map.empty

    member _.TryAcquire(principal) =
        use _wait = AdmissionLease.observeWait AdmissionGate.PrincipalRequest

        let accepted =
            lock sync (fun () ->
                let count = Map.tryFind principal counts |> Option.defaultValue 0

                if count = AdmissionPolicy.inFlightPerPrincipal then
                    false
                else
                    counts <- Map.add principal (count + 1) counts
                    true)

        if accepted then
            let active = AdmissionLease.observeWork AdmissionGate.PrincipalRequest

            Some(
                AdmissionLease.once (fun () ->
                    lock sync (fun () ->
                        match counts[principal] with
                        | 1 -> counts <- Map.remove principal counts
                        | count -> counts <- Map.add principal (count - 1) counts)

                    active.Dispose())
            )
        else
            None

/// Minimal API results execute after the handler returns. The request scope owns their permit.
type internal RequestCapacity() =
    let mutable owned: IDisposable option = None

    member _.Own(lease: IDisposable) =
        match owned with
        | Some _ -> invalidOp "A request already owns its workload capacity."
        | None -> owned <- Some lease

    interface IDisposable with
        member _.Dispose() =
            owned |> Option.iter _.Dispose()
            owned <- None

/// Delivery has a process limit and one in-flight object per principal.
type internal DeliveryAdmission(limit: int, gate: AdmissionGate) =
    let sync = obj ()
    let mutable owners: Set<PrincipalKey> = Set.empty

    member _.TryAcquire(principal) =
        use _wait = AdmissionLease.observeWait gate

        let acquired =
            lock sync (fun () ->
                if owners.Count >= limit || Set.contains principal owners then
                    false
                else
                    owners <- Set.add principal owners
                    true)

        if acquired then
            let active = AdmissionLease.observeWork gate

            Some(
                AdmissionLease.once (fun () ->
                    lock sync (fun () -> owners <- Set.remove principal owners)
                    active.Dispose())
            )
        else
            None

type internal AttachmentTransferAdmission() =
    inherit DeliveryAdmission(AdmissionPolicy.attachmentTransfers, AdmissionGate.AttachmentTransfer)

/// Each principal's bytes over time: a full budget holds burstBytes and refills at bytesPerHour.
/// One admission costs its bytes, or minimumCharge when that is more. Full budgets are forgotten, so
/// only principals charged within the last refill period are retained.
type internal ByteBudget
    (bytesPerHour: int64, burstBytes: int64, minimumCharge: int64, elapsed: unit -> TimeSpan) =
    let sync = obj ()
    let mutable budgets: Map<PrincipalKey, float * TimeSpan> = Map.empty
    let rate = float bytesPerHour / 3600.
    let burst = float burstBytes

    let available now (bytes, at: TimeSpan) =
        min burst (bytes + (now - at).TotalSeconds * rate)

    let current now principal =
        Map.tryFind principal budgets
        |> Option.map (available now)
        |> Option.defaultValue burst

    let cost bytes =
        if bytes < 0L || bytes > burstBytes then
            invalidArg (nameof bytes) "One admission lies within one budget."

        float (max bytes minimumCharge)

    let secondsUntil now principal cost =
        match cost - current now principal with
        | missing when missing > 0. -> Some(int64 (ceil (missing / rate)))
        | _ -> None

    /// The whole seconds until the budget holds the bytes; None when it holds them now.
    member _.SecondsUntil(principal: PrincipalKey, bytes: int64) =
        let cost = cost bytes
        lock sync (fun () -> secondsUntil (elapsed ()) principal cost)

    /// Charges the bytes, or returns the whole seconds until the budget holds them.
    member _.TryCharge(principal: PrincipalKey, bytes: int64) =
        let cost = cost bytes

        lock sync (fun () ->
            let now = elapsed ()

            match secondsUntil now principal cost with
            | Some seconds -> Error seconds
            | None ->
                budgets <-
                    budgets
                    |> Map.add principal (current now principal - cost, now)
                    |> Map.filter (fun _ budget -> available now budget < burst)

                Ok())

    member _.Retained = lock sync (fun () -> budgets.Count)

    static member internal Clock() =
        let started = Diagnostics.Stopwatch.GetTimestamp()
        fun () -> Diagnostics.Stopwatch.GetElapsedTime started

/// The attachment bytes one principal uploads.
type internal UploadBudget(elapsed) =
    inherit
        ByteBudget(
            AdmissionPolicy.uploadBytesPerHour,
            AdmissionPolicy.uploadBurstBytes,
            0L,
            elapsed
        )

    new() = UploadBudget(ByteBudget.Clock())

/// The request bytes of the changes one principal executes, uploads included.
type internal ChangeBudget(elapsed) =
    inherit
        ByteBudget(
            AdmissionPolicy.changeBytesPerHour,
            AdmissionPolicy.changeBurstBytes,
            AdmissionPolicy.minimumChangeBytes,
            elapsed
        )

    new() = ChangeBudget(ByteBudget.Clock())

type internal CsvDeliveryAdmission() =
    inherit DeliveryAdmission(AdmissionPolicy.csvDeliveries, AdmissionGate.CsvDelivery)

[<NoEquality; NoComparison>]
type private PrincipalPartition =
    {
        Limiter: ConcurrencyLimiter
        mutable Holders: int
    }

/// Canonical authenticated identities own only live admissions, never an unbounded retained cache.
type internal PrincipalAdmission(permits, queuedWriters) =
    do
        if
            permits < 1
            || permits > AdmissionPolicy.maximumCorePermits
            || queuedWriters < 0
            || queuedWriters > AdmissionPolicy.maximumQueuedWriters
        then
            invalidArg
                (nameof permits)
                "Admission capacities exceed the per-process resource policy."

    // The configured core permit count bounds each process storage workload.
    let reads = AdmissionLease.limiter permits AdmissionPolicy.ingress
    let writes = AdmissionLease.limiter permits queuedWriters
    let sync = obj ()
    let mutable closed = false

    let mutable partitions: Map<PrincipalKey * RequestWorkload, PrincipalPartition> =
        Map.empty

    let capacity =
        function
        | RequestWorkload.Read -> 2
        | RequestWorkload.Write -> 1

    let workload =
        function
        | RequestWorkload.Read -> reads
        | RequestWorkload.Write -> writes

    let release key partition =
        lock sync (fun () ->
            partition.Holders <- partition.Holders - 1

            if partition.Holders = 0 then
                partitions <- Map.remove key partitions
                partition.Limiter.Dispose())

    // Queued requests own a reference too: releasing an active request must not dispose their FIFO.
    let reserve key =
        lock sync (fun () ->
            if closed then
                None
            else
                let available =
                    match Map.tryFind key partitions with
                    | Some value -> Some value
                    | None when partitions.Count < AdmissionPolicy.maximumPartitions ->
                        let queued =
                            if snd key = RequestWorkload.Read then
                                8
                            else
                                AdmissionPolicy.principalWriteQueue

                        let value =
                            {
                                Limiter = AdmissionLease.limiter (capacity (snd key)) queued
                                Holders = 0
                            }

                        partitions <- Map.add key value partitions
                        Some value
                    | _ -> None

                available
                |> Option.map (fun partition ->
                    partition.Holders <- partition.Holders + 1
                    partition, AdmissionLease.once (fun () -> release key partition)))

    member _.ActivePartitions = lock sync (fun () -> partitions.Count)

    member _.ActiveReads =
        int64 permits - (reads.GetStatistics() |> nonNull).CurrentAvailablePermits

    member _.QueuedReads =
        lock sync (fun () ->
            partitions
            |> Map.toSeq
            |> Seq.sumBy (fun ((_, kind), partition) ->
                if kind = RequestWorkload.Read then
                    (partition.Limiter.GetStatistics() |> nonNull).CurrentQueuedCount
                else
                    0L))

    member _.QueuedWriters = (writes.GetStatistics() |> nonNull).CurrentQueuedCount

    member _.Acquire(principal, kind, token: CancellationToken) =
        task {
            let gate =
                match kind with
                | RequestWorkload.Read -> AdmissionGate.Read
                | RequestWorkload.Write -> AdmissionGate.Write

            use _wait = AdmissionLease.observeWait gate

            match reserve (principal, kind) with
            | None -> return None
            | Some(partition, owner) ->
                use waiting = CancellationTokenSource.CreateLinkedTokenSource token

                if kind = RequestWorkload.Read then
                    waiting.CancelAfter(TimeSpan.FromSeconds 5.0)
                else
                    waiting.CancelAfter AdmissionPolicy.principalWriteQueueWait

                try
                    let! principalLease = partition.Limiter.AcquireAsync(1, waiting.Token)

                    if not principalLease.IsAcquired then
                        principalLease.Dispose()
                        owner.Dispose()
                        return None
                    else
                        try
                            let globalToken =
                                if kind = RequestWorkload.Read then waiting.Token else token

                            let! lease = (workload kind).AcquireAsync(1, globalToken)

                            if lease.IsAcquired then
                                let observation = AdmissionLease.observeWork gate

                                return
                                    Some(
                                        AdmissionLease.once (fun () ->
                                            try
                                                lease.Dispose()
                                            finally
                                                principalLease.Dispose()
                                                owner.Dispose()
                                                observation.Dispose())
                                    )
                            else
                                lease.Dispose()
                                principalLease.Dispose()
                                owner.Dispose()
                                return None
                        with error ->
                            principalLease.Dispose()
                            return raise error
                with
                | :? OperationCanceledException as error when
                    error.CancellationToken = waiting.Token && token.IsCancellationRequested
                    ->
                    owner.Dispose()
                    return raise (OperationCanceledException(token))
                | :? OperationCanceledException when not token.IsCancellationRequested ->
                    owner.Dispose()
                    return None
                | error ->
                    owner.Dispose()
                    return raise error
        }

    interface IDisposable with
        member _.Dispose() =
            lock sync (fun () -> closed <- true)
            reads.Dispose()
            writes.Dispose()

            lock sync (fun () ->
                for KeyValue(_, partition) in partitions do
                    partition.Limiter.Dispose())
