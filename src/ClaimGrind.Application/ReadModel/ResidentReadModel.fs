namespace ClaimGrind.Application.ReadModel

open System
open System.Buffers.Binary
open System.Collections.Generic
open System.Globalization
open System.Security.Cryptography
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Storage

[<Struct; NoEquality; NoComparison>]
type internal MoneyColumn = { Amount: decimal; Currency: string }

/// One case. Public facts are plain. The private facts that select, order, count and total cases
/// are concealed. Free text and display values are not held here.
[<Struct; NoEquality; NoComparison>]
type internal CaseRow =
    {
        CaseId: Guid
        Reference: string
        Revision: int64
        Lifecycle: string
        Status: string voption
        Outcome: string voption
        ChangedAt: DateTimeOffset
        Registered: DateOnly
        Closed: DateOnly voption
        LastActivity: DateOnly
        Responsible: Concealed<Guid voption>
        FollowUp: Concealed<DateOnly voption>
        DeadlineDue: Concealed<DateOnly voption>
        Progress: Concealed<string voption>
        ReceivedOn: Concealed<DateOnly voption>
        Claimed: Concealed<MoneyColumn voption>
        Payable: Concealed<MoneyColumn voption>
        PaymentReview: Concealed<bool voption>
        Totals: Concealed<Map<Currency, CurrencyPaymentTotals>>
    }

/// One reminder. Its state is public; its plan is private. The action text is not held here.
[<Struct; NoEquality; NoComparison>]
type internal ReminderRow =
    {
        ReminderId: Guid
        CaseId: Guid
        Revision: int64
        State: string voption
        Due: Concealed<DateOnly voption>
        Kind: Concealed<string voption>
        DoneOn: Concealed<DateOnly voption>
    }

[<Struct; NoEquality; NoComparison>]
type internal GrantColumn = { Role: string; Case: Guid voption }

/// One actor and its grants. Display name and contact are not held here.
[<NoEquality; NoComparison>]
type internal ActorRow =
    {
        ActorId: Guid
        Revision: int64
        PrincipalKind: string
        Enabled: bool
        Grants: GrantColumn array
    }

/// The rows a projection delta stands for, by the same derivation as the database projection.
module internal ReadModelRows =
    let private date (value: CalendarDate option) =
        value |> Option.map CalendarDate.value |> ValueOption.ofOption

    let private money (value: Money option) =
        value
        |> Option.map (fun money ->
            {
                Amount = Money.value money
                Currency = String.Intern(Money.currency money)
            })
        |> ValueOption.ofOption

    let case (delta: FamilyProjectionDelta) =
        let snapshot = delta.Snapshot
        let index = delta.Index
        let dates = delta.ReportDates

        {
            CaseId = CaseId.value snapshot.CaseId
            Reference = CaseReference.format snapshot.Reference
            Revision = Revision.value snapshot.Revision
            Lifecycle = CaseState.token snapshot.State
            Status = index.Status |> Option.map CaseStatus.token |> ValueOption.ofOption
            Outcome = index.Outcome |> Option.map ClosureOutcome.token |> ValueOption.ofOption
            ChangedAt = index.ChangedAt
            Registered = CalendarDate.value dates.Registered
            Closed = date dates.Closed
            LastActivity = CalendarDate.value dates.LastActivity
            Responsible =
                Concealed(index.Responsible |> Option.map ActorId.value |> ValueOption.ofOption)
            FollowUp = Concealed(date index.FollowUp)
            DeadlineDue = Concealed(date index.DeadlineDue)
            Progress =
                Concealed(index.Progress |> Option.map CaseProgress.token |> ValueOption.ofOption)
            ReceivedOn = Concealed(date index.ReceivedOn)
            Claimed = Concealed(money index.Claimed)
            Payable = Concealed(money index.Payable)
            PaymentReview = Concealed(ValueOption.ofOption index.PaymentReview)
            Totals = Concealed(PartProjections.financialTotals delta)
        }

    let reminder caseId (projection: ReminderProjection) =
        let snapshot =
            Reminder.ofValue projection.Id caseId projection.Revision projection.Value

        {
            ReminderId = ReminderId.value projection.Id
            CaseId = CaseId.value caseId
            Revision = Revision.value projection.Revision
            State =
                snapshot
                |> Option.map (Reminder.state >> ReminderState.token)
                |> ValueOption.ofOption
            Due = Concealed(snapshot |> Option.map Reminder.due |> date)
            Kind =
                Concealed(
                    snapshot
                    |> Option.map (Reminder.kind >> ReminderKind.token)
                    |> ValueOption.ofOption
                )
            DoneOn = Concealed(snapshot |> Option.bind Reminder.doneOn |> date)
        }

    let actor (person: PersonProjection) =
        let kind, _, _ = PrincipalKey.parts person.Actor.Principal

        {
            ActorId = ActorId.value person.Actor.ActorId
            Revision = Revision.value person.Revision
            PrincipalKind =
                match kind with
                | PrincipalKind.Human -> PrincipalKind.humanToken
                | PrincipalKind.Service -> PrincipalKind.serviceToken
            Enabled = person.Actor.Enabled
            Grants =
                person.Grants
                |> Map.toArray
                |> Array.map (fun (grant, _) ->
                    {
                        Role = Role.token grant.Role
                        Case =
                            match grant.Scope with
                            | Scope.Installation -> ValueNone
                            | Scope.Case id -> ValueSome(CaseId.value id)
                    })
        }

module private Ordinals =
    let upsert (ordinals: Dictionary<Guid, int>) (rows: ResizeArray<'row>) key row =
        match ordinals.TryGetValue key with
        | true, ordinal ->
            rows[ordinal] <- row
            ordinal
        | false, _ ->
            let ordinal = rows.Count
            ordinals.Add(key, ordinal)
            rows.Add row
            ordinal

/// The read model the writer keeps in process memory, derived from the verified fold's projection
/// deltas. It is never persisted. One writer applies deltas; readers come with the read paths.
[<Sealed>]
type internal ResidentReadModel(keys: ResidentKeys) =
    let caseOrdinals = Dictionary<Guid, int>()
    let cases = ResizeArray<CaseRow>()
    let reminderOrdinals = Dictionary<Guid, int>()
    let reminders = ResizeArray<ReminderRow>()
    let actors = Dictionary<Guid, ActorRow>()
    let caseSearch = SearchIndex keys

    /// The one apply step for a family, bulk or live. A delta carries the whole case row and the
    /// child rows it changes.
    member _.ApplyFamily(delta: FamilyProjectionDelta) =
        let row = ReadModelRows.case delta
        let ordinal = Ordinals.upsert caseOrdinals cases row.CaseId row

        caseSearch.Set(
            ordinal,
            row.CaseId,
            Array.choose id [| delta.Index.SearchText; delta.Index.WorkSearchText |]
        )

        for reminder in delta.Reminders do
            let row = ReadModelRows.reminder delta.Snapshot.CaseId reminder
            Ordinals.upsert reminderOrdinals reminders row.ReminderId row |> ignore

    /// The one apply step for a person. A person's projection carries all of its grants.
    member _.ApplyPerson(person: PersonProjection) =
        let row = ReadModelRows.actor person
        actors[row.ActorId] <- row

    /// Visible cases whose case or handling text contains the query, in ordinal order and lazily:
    /// visibility applies to the postings before any text is unsealed, counted or paged.
    member _.SearchCases(query: CaseSearchText, visible: CaseRow -> bool) =
        caseSearch.Search(
            CaseSearchText.value query,
            (fun ordinal -> visible cases[ordinal]),
            fun ordinal -> cases[ordinal].CaseId
        )
        |> Seq.map (fun ordinal -> cases[ordinal])

    member _.Cases = cases :> IReadOnlyList<CaseRow>
    member internal _.CaseSearch = caseSearch
    member _.Reminders = reminders :> IReadOnlyList<ReminderRow>
    member _.Actors = actors.Values :> IReadOnlyCollection<ActorRow>

module internal ResidentReadModel =
    /// The model of a whole verified history, from the rows the fold's finish step compares.
    let build
        keys
        (families: Map<CaseId, FamilyProjectionDelta>)
        (people: Map<'person, PersonProjection>)
        =
        let model = ResidentReadModel keys

        for family in families.Values do
            model.ApplyFamily family

        for person in people.Values do
            model.ApplyPerson person

        model.CaseSearch.TrimExcess()
        model

/// Writes canonical, length-prefixed values into a hash.
[<Sealed>]
type private DigestStream(hash: IncrementalHash) =
    let buffer = Array.zeroCreate<byte> 8

    member _.Byte(value: byte) =
        buffer[0] <- value
        hash.AppendData(buffer, 0, 1)

    member _.Int32(value: int) =
        BinaryPrimitives.WriteInt32LittleEndian(buffer.AsSpan(), value)
        hash.AppendData(buffer, 0, 4)

    member _.Int64(value: int64) =
        BinaryPrimitives.WriteInt64LittleEndian(buffer.AsSpan(), value)
        hash.AppendData(buffer, 0, 8)

    member this.Bytes(value: byte array) =
        this.Int32 value.Length
        hash.AppendData value

    member this.Text(value: string) =
        this.Bytes(Encoding.UTF8.GetBytes value)

    member this.Guid(value: Guid) = this.Bytes(value.ToByteArray true)
    member this.Date(value: DateOnly) = this.Int32 value.DayNumber
    member this.Flag(value: bool) = this.Byte(if value then 1uy else 0uy)

    member this.Optional (write: 'value -> unit) (value: 'value voption) =
        match value with
        | ValueSome value ->
            this.Byte 1uy
            write value
        | ValueNone -> this.Byte 0uy

/// The read model's content digest. Records go in canonical-key order. Public values go into a
/// plain SHA-256 stream; private values, each beside its record's key, go into an HMAC stream
/// under a key that only holders of the installation data key derive, so no unkeyed hash of a
/// private value is formed. Ordinals, capacity and apply order do not enter it.
module internal ReadModelDigest =
    let private money (stream: DigestStream) (value: MoneyColumn) =
        stream.Text(value.Amount.ToString CultureInfo.InvariantCulture)
        stream.Text value.Currency

    let private cases (plain: DigestStream) (secret: DigestStream) (rows: CaseRow seq) =
        for row in rows |> Seq.sortBy _.CaseId do
            plain.Guid row.CaseId
            plain.Text row.Reference
            plain.Int64 row.Revision
            plain.Text row.Lifecycle
            plain.Optional plain.Text row.Status
            plain.Optional plain.Text row.Outcome
            plain.Int64 row.ChangedAt.UtcTicks
            plain.Date row.Registered
            plain.Optional plain.Date row.Closed
            plain.Date row.LastActivity
            secret.Guid row.CaseId
            secret.Optional secret.Guid (row.Responsible.Reveal())
            secret.Optional secret.Date (row.FollowUp.Reveal())
            secret.Optional secret.Date (row.DeadlineDue.Reveal())
            secret.Optional secret.Text (row.Progress.Reveal())
            secret.Optional secret.Date (row.ReceivedOn.Reveal())
            secret.Optional (money secret) (row.Claimed.Reveal())
            secret.Optional (money secret) (row.Payable.Reveal())
            secret.Optional secret.Flag (row.PaymentReview.Reveal())
            let totals = row.Totals.Reveal()
            secret.Int32 totals.Count

            for KeyValue(currency, total) in totals do
                secret.Text(Currency.format currency)
                secret.Text(DecimalTotal.format total.Paid)
                secret.Text(DecimalTotal.format total.Returned)

    let private reminders (plain: DigestStream) (secret: DigestStream) (rows: ReminderRow seq) =
        for row in rows |> Seq.sortBy _.ReminderId do
            plain.Guid row.ReminderId
            plain.Guid row.CaseId
            plain.Int64 row.Revision
            plain.Optional plain.Text row.State
            secret.Guid row.ReminderId
            secret.Optional secret.Date (row.Due.Reveal())
            secret.Optional secret.Text (row.Kind.Reveal())
            secret.Optional secret.Date (row.DoneOn.Reveal())

    let private actors (plain: DigestStream) (rows: ActorRow seq) =
        for row in rows |> Seq.sortBy _.ActorId do
            plain.Guid row.ActorId
            plain.Int64 row.Revision
            plain.Text row.PrincipalKind
            plain.Flag row.Enabled
            plain.Int32 row.Grants.Length

            for grant in row.Grants |> Array.sortBy (fun grant -> grant.Role, grant.Case) do
                plain.Text grant.Role
                plain.Optional plain.Guid grant.Case

    /// Each case's unsealed texts, so the digest covers the plaintext and not its sealing.
    let private caseTexts (secret: DigestStream) (model: ResidentReadModel) =
        for ordinal in
            Seq.init model.Cases.Count id
            |> Seq.sortBy (fun ordinal -> model.Cases[ordinal].CaseId) do
            let id = model.Cases[ordinal].CaseId
            let texts = model.CaseSearch.Texts(ordinal, id)
            secret.Guid id
            secret.Int32 texts.Length

            for text in texts do
                secret.Text text

    /// Every posting by token, with its cases by key, so an index that disagrees with the texts
    /// changes the digest.
    let private postings (secret: DigestStream) (model: ResidentReadModel) =
        for KeyValue(token, posting) in model.CaseSearch.Postings |> Seq.sortBy _.Key do
            secret.Bytes(BitConverter.GetBytes token)
            secret.Int32 posting.Count

            for id in posting |> Seq.map (fun ordinal -> model.Cases[ordinal].CaseId) |> Seq.sort do
                secret.Guid id

    /// `keyed` is the installation's read-model HMAC; the caller owns it.
    let compute (keyed: IncrementalHash) (head: LedgerPosition) (model: ResidentReadModel) =
        use plainHash = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let plain = DigestStream plainHash
        let secret = DigestStream keyed

        let section (name: string) count =
            plain.Text name
            plain.Int32 count
            secret.Text name

        plain.Text "claimgrind/read-model"
        plain.Int64(Sequence.value head.Sequence)
        plain.Bytes(EntryHash.toBytes head.EntryHash)
        section "cases" model.Cases.Count
        cases plain secret model.Cases
        section "reminders" model.Reminders.Count
        reminders plain secret model.Reminders
        section "actors" model.Actors.Count
        actors plain model.Actors
        let search = model.CaseSearch
        section "case search" search.Postings.Count
        caseTexts secret model
        postings secret model

        SHA256.HashData(Array.append (plainHash.GetHashAndReset()) (keyed.GetHashAndReset()))
