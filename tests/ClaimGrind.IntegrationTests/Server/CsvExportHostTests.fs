module ClaimGrind.IntegrationTests.CsvExportHostTests

open System
open System.Text
open System.Threading
open System.Threading.Tasks
open System.Collections.Generic
open Expecto
open Microsoft.Extensions.DependencyInjection
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.Presentation
open ClaimGrind.Wire
open ClaimGrind.Wire.Export
open ClaimGrind.Json
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = CancellationToken.None

let private read =
    function
    | Outcome.Succeeded value -> value
    | value -> failtestf "Expected authorized query: %A" value

let private render =
    // The host embeds the source catalog; this test consumes the same existing CSV presentation contract.
    use stream =
        typeof<RouteReply>
            .Assembly.GetManifestResourceStream("ClaimGrind.Localization.en.core.json")
        |> nonNull

    use buffer = new IO.MemoryStream()
    stream.CopyTo buffer
    let entries, _ = LocalizationPolicy.load "en" [ buffer.ToArray() ] []

    let catalog =
        entries |> Map.toList |> Messages.catalog |> Result.defaultWith failtest

    Messages.render catalog

let private collect
    (header: byte array)
    (readPage: string option -> Task<'page>)
    (encode: 'page -> byte array)
    (next: 'page -> string option)
    =
    task {
        use bytes = new IO.MemoryStream()
        bytes.Write(header: byte array)
        let mutable cursor = None
        let mutable finished = false

        while not finished do
            let! page = readPage cursor
            bytes.Write(encode page)
            cursor <- next page
            finished <- cursor.IsNone

        return bytes.ToArray()
    }

let private qualify () =
    task {
        let principal =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (fun _ -> failtest "Synthetic principal")

        let! database = PostgresFixture.createFor principal

        try
            let fixture = database.Fixture
            let! service = caseWorker fixture

            let registration =
                Submissions.fields (RegistrationInput.values DomainInputs.registration)
                |> Map.add
                    (TaskCollectionId.input TaskCollectionId.Parties)
                    (SubmissionValue.Rows
                        [
                            Map.ofList
                                [
                                    Submissions.input InputTarget.PartyRole,
                                    SubmissionValue.Text "CLAIMANT"
                                    Submissions.input InputTarget.PartyName,
                                    SubmissionValue.Text "=CSV α \"quoted\""
                                ]
                        ])

            for index in 1..51 do
                let reference = sprintf "CSV-%03d" index

                let! opened =
                    ApprovedService.executeSubmission
                        service
                        (request
                            fixture
                            (10000 + index)
                            reference
                            0L
                            "case.open"
                            (Map.add
                                (Submissions.field BusinessField.PolicyNumber)
                                (SubmissionValue.Text reference)
                                registration))
                        token

                accepted opened |> ignore

            let! context = Service.context service () token

            let today =
                match (read context).Requester with
                | RequesterState.Active value -> value.Runtime.Basis.BusinessDate
                | value -> failtestf "%A" value

            let target = caseTarget fixture "CSV-001"

            for index in 1..51 do
                let input =
                    Submissions.create
                        "reminder.create"
                        (id fixture (20000 + index))
                        (Binding.ReminderNew target)
                        (Submissions.reminderPlan
                            (sprintf "+CSV α \"%d\"" index)
                            ((today.AddDays 1)
                                .ToString("yyyy-MM-dd", Globalization.CultureInfo.InvariantCulture)))

                let! reply = ApprovedService.executeSubmission service input token
                accepted reply |> ignore

            let! note =
                ApprovedService.executeSubmission
                    service
                    (Submissions.create
                        "note.add"
                        (id fixture 40000)
                        (Binding.NoteNew target)
                        (Map.ofList
                            [
                                TaskInputId.Target InputTarget.NoteText,
                                SubmissionValue.Text "Quoted α\n=CSV \"note\""
                            ]))
                    token

            accepted note |> ignore

            for index in 1..51 do
                let key =
                    PrincipalKey.service
                        TestServerFixture.oidc.Issuer.AbsoluteUri
                        (sprintf "csv-service-%d" index)
                    |> Result.defaultWith (fun _ -> failtest "Principal")

                let values =
                    Map.fold
                        (fun values key value -> Map.add key value values)
                        (Submissions.principal key)
                        (Submissions.profile
                            {
                                ActorProfileInput.DisplayName = sprintf "=CSV α \"person %d\"" index
                                DigestEmail = None
                                Contact = None
                            })

                let! reply =
                    ApprovedService.executeSubmission
                        service
                        (Submissions.create
                            "people.register"
                            (id fixture (30000 + index))
                            (Binding.PeopleNew Revision.zero)
                            values)
                        token

                acceptedPeople reply

            let mutable inject = false
            let mutable reads = 0
            let observed = ResizeArray<int64>()
            let mutable capacity: PrincipalAdmission option = None
            let mutable afterFirst: unit -> Task<unit> = fun () -> Task.FromResult()

            let decorate (store: IStore) =
                { new IStore with
                    member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

                    member _.KeyAttachment attachment = store.KeyAttachment attachment
                    member _.Context query = store.Context query
                    member _.Write operation = store.Write operation

                    member _.Read operation =
                        task {
                            let! result = store.Read operation

                            if inject then
                                reads <- reads + 1
                                observed.Add(capacity.Value.ActiveReads)

                                if reads = 1 then
                                    do! afterFirst ()

                            return result
                        }
                }

            do! TestServerFixture.waitForFreshBrowserProof database principal

            use host =
                new TestServerFixture.Host(
                    true,
                    installationId = fixture.InstallationId,
                    forActor =
                        (fun principal -> core fixture principal |> Service.mapStore decorate),
                    sessions = TestServerFixture.sessionStore database
                )

            capacity <- Some(host.Services.GetRequiredService<PrincipalAdmission>())
            let! _ = host.LoginProtected()
            let! credential = host.Token()

            let filter =
                { CaseListFilter.empty<string> with
                    Text = Some "CSV-"
                }

            let timeline =
                {
                    CaseTimelineRequest.Target = target
                    Filter = None
                    AfterCursor = None
                    Limit = Paging.MaximumPageSize
                }

            let reminders =
                {
                    Traversal = None
                    ReminderListRequest.Target = Some target
                    View = None
                    State = Some(ReminderStateSelection.State ReminderState.Pending)
                    Kind = None
                    DeadlineOutcome = None
                    Due = None
                    Assignment = None
                    Text = None
                    AfterCursor = None
                    Limit = Paging.MaximumPageSize
                    IncludeInactive = None
                }

            let people =
                {
                    PeopleHistoryRequest.TargetActorId = None
                    AfterCursor = None
                    Limit = Paging.MaximumPageSize
                }

            let export selection expected =
                task {
                    use! response =
                        host.CallResponse(
                            ExportTransport.token,
                            Codec.encode ExportTransport.request selection,
                            credential
                        )

                    let! actual = response.Content.ReadAsByteArrayAsync()
                    Expect.equal (int response.StatusCode) 200 "Complete CSV success"

                    Expect.equal
                        (nonNull response.Content.Headers.ContentType).MediaType
                        "text/csv"
                        "CSV media writer"

                    Expect.equal
                        response.Content.Headers.ContentLength
                        (Nullable(int64 actual.Length))
                        "Exact complete encoded length"

                    Expect.equal
                        (response.Content.Headers.ContentEncoding |> Seq.toList)
                        [ "identity" ]
                        "Identity encoding"

                    Expect.stringContains
                        (string response.Headers.CacheControl)
                        "no-transform"
                        "No compression/transformation"

                    Expect.stringContains
                        (string response.Headers.CacheControl)
                        "no-store"
                        "Private response"

                    Expect.equal
                        (response.Headers.GetValues("ClaimGrind-Installation") |> Seq.exactlyOne)
                        (fixture.InstallationId.ToString("D"))
                        "Authoritative installation echo"

                    Expect.equal
                        ((nonNull (nonNull response.Content.Headers.ContentDisposition).FileName)
                            .Trim('"'))
                        (ExportTransport.filename selection)
                        "Fixed safe filename"

                    Expect.equal
                        actual
                        expected
                        "Matches existing authorized Wire CSV bytes across every page"

                    return Encoding.UTF8.GetString actual
                }

            let trail kind =
                task {
                    use! connection = database.OwnerSource.OpenConnectionAsync(token)

                    return!
                        DatabaseSession.rows
                            connection
                            ("SELECT export_query,export_row_count,export_filtered::text "
                             + "FROM claimgrind.disclosure_trail WHERE kind=$1 AND outcome='SUCCEEDED' ORDER BY id")
                            [| box kind |]
                            token
                }

            let! cases =
                collect
                    CaseCsv.csvHeader
                    (fun cursor ->
                        task {
                            let! result =
                                Service.list
                                    service
                                    {
                                        Traversal = None
                                        Filter = filter
                                        Page =
                                            {
                                                AfterCursor = cursor
                                                Limit = Paging.MaximumPageSize
                                            }
                                    }
                                    token in

                            return read result
                        })
                    (fun (page: CaseSummaryPage) -> CaseCsv.csvRows page.Basis page.Items)
                    _.NextCursor

            let! caseText = export (ExportSelection.Cases filter) cases
            Expect.stringContains caseText "'=CSV" "Spreadsheet formula neutralization in case rows"

            let! events =
                collect
                    TimelineCsv.csvHeader
                    (fun cursor ->
                        task {
                            let! result =
                                Service.timelineForExport
                                    service
                                    { timeline with AfterCursor = cursor }
                                    token in

                            return read result
                        })
                    TimelineCsv.csvRows
                    _.NextCursor

            let! priorCaseReads = trail "CASE_READ"
            let! eventText = export (ExportSelection.Timeline timeline) events
            Expect.stringContains eventText "'+CSV" "Timeline formula neutralization"
            let! subsequentCaseReads = trail "CASE_READ"

            Expect.equal
                subsequentCaseReads.Length
                priorCaseReads.Length
                "Timeline export discloses once for the document"

            let! reminderBytes =
                collect
                    ReminderCsv.csvHeader
                    (fun cursor ->
                        task {
                            let! result =
                                Service.reminders
                                    service
                                    { reminders with AfterCursor = cursor }
                                    token in

                            return read result
                        })
                    (fun (page: ReminderPage) -> ReminderCsv.csvRows render page.Items)
                    _.NextCursor

            let! reminderText = export (ExportSelection.Reminders reminders) reminderBytes
            Expect.stringContains reminderText "'+CSV" "Reminder formula neutralization"

            let! peopleBytes =
                collect
                    PeopleHistoryCsv.csvHeader
                    (fun cursor ->
                        task {
                            let! result =
                                Service.peopleHistory
                                    service
                                    { people with AfterCursor = cursor }
                                    token in

                            return read result
                        })
                    (fun (page: PeopleHistoryPage) -> PeopleHistoryCsv.csvRows render page.Entries)
                    _.NextCursor

            let! peopleText = export (ExportSelection.PeopleHistory people) peopleBytes
            Expect.stringContains peopleText "'=CSV" "People history formula neutralization"

            let! empty =
                export
                    (ExportSelection.Cases
                        { filter with
                            Text = Some "no-such-csv-selection"
                        })
                    CaseCsv.csvHeader

            Expect.equal
                empty
                (Encoding.UTF8.GetString CaseCsv.csvHeader)
                "Authorized empty query is header-only"

            let! audited = trail "EXPORT"

            Expect.sequenceEqual
                (audited |> List.map (DatabaseSession.value<string> 0))
                [ "case.list"; "case.timeline"; "reminder.list"; "people.history"; "case.list" ]
                "Each complete export has exactly one ordered event"

            Expect.equal
                (audited |> List.map (DatabaseSession.value<int> 1) |> List.head)
                51
                "The case export records data rows without its header"

            let emptyEvent = List.last audited

            Expect.equal
                (DatabaseSession.value<int> 1 emptyEvent)
                0
                "An empty export records zero rows"

            let selection = DatabaseSession.value<string> 2 emptyEvent

            Expect.stringContains selection "true" "An authored filter is recorded by its presence"

            Expect.isFalse
                (selection.Contains("no-such-csv-selection"))
                "The authored filter stays private"

            let paged filter continuation =
                host.SendResponse(
                    System.Net.Http.HttpMethod.Post,
                    ExportTransport.path,
                    Some(Codec.encode ExportTransport.request (ExportSelection.Cases filter)),
                    [
                        "Origin",
                        (nonNull host.Client.BaseAddress).GetLeftPart(UriPartial.Authority)
                        "X-ClaimGrind-Antiforgery", credential
                        "ClaimGrind-Contract", ContractIdentity.value
                        "ClaimGrind-Installation", fixture.InstallationId.ToString("D")
                        ExportTransport.pageSizeHeader, "50"
                        match continuation with
                        | Some cursor -> ExportTransport.afterHeader, cursor
                        | None -> ()
                    ]
                )

            use! firstPage = paged filter None
            let! firstBytes = firstPage.Content.ReadAsByteArrayAsync()

            let continuation =
                firstPage.Headers.GetValues ExportTransport.nextHeader |> Seq.exactlyOne

            use! lastPage = paged filter (Some continuation)
            let! lastBytes = lastPage.Content.ReadAsByteArrayAsync()

            Expect.equal
                (Array.append firstBytes lastBytes)
                cases
                "Two audited pages reproduce the bounded download"

            Expect.isFalse
                (lastPage.Headers.Contains ExportTransport.nextHeader)
                "The last page exhausts the traversal"

            use! transplanted = paged { filter with Text = Some "CSV-01" } (Some continuation)
            let! rejected = transplanted.Content.ReadAsByteArrayAsync()

            match Codec.decode Limits.MaximumResponseBytes ExportTransport.failure rejected with
            | Ok(ExportFailure.Rejected _) -> ()
            | value -> failtestf "A cursor cannot cross export selections: %A" value

            use! ownerConnection = database.OwnerSource.OpenConnectionAsync(token)

            let! _ =
                DatabaseSession.execute
                    ownerConnection
                    "ALTER TABLE claimgrind.disclosure_trail RENAME TO csv_trail_failure"
                    [||]
                    token

            try
                use! unaudited =
                    host.CallResponse(
                        ExportTransport.token,
                        Codec.encode ExportTransport.request (ExportSelection.Cases filter),
                        credential
                    )

                let! reply = unaudited.Content.ReadAsByteArrayAsync()

                Expect.equal
                    (nonNull unaudited.Content.Headers.ContentType).MediaType
                    "application/json"
                    "A failed trail insert releases no CSV bytes or headers"

                Expect.equal
                    (Codec.decode Limits.MaximumResponseBytes ExportTransport.failure reply)
                    (Ok(ExportFailure.Failed CoreFault.SchemaMismatch))
                    "A complete query with a failed disclosure insert returns the store fault"
            finally
                DatabaseSession.execute
                    ownerConnection
                    "ALTER TABLE claimgrind.csv_trail_failure RENAME TO disclosure_trail"
                    [||]
                    token
                |> _.GetAwaiter().GetResult()
                |> ignore

            inject <- true
            reads <- 0
            observed.Clear()

            afterFirst <-
                fun () ->
                    task {
                        for ordinal, role in
                            [ 60001, Role.CaseHandler; 60002, Role.PaymentRecorder ] do
                            let! reply =
                                grant
                                    service
                                    (id fixture ordinal)
                                    principal
                                    {
                                        Role = role
                                        Scope = GrantTarget.Installation
                                    }
                                    false

                            acceptedPeople reply
                    }

            use! revoked =
                host.CallResponse(
                    ExportTransport.token,
                    Codec.encode ExportTransport.request (ExportSelection.Cases filter),
                    credential
                )

            let! revokedBytes = revoked.Content.ReadAsByteArrayAsync()

            Expect.equal
                (nonNull revoked.Content.Headers.ContentType).MediaType
                "application/json"
                "Page-two authorization refusal has no successful partial CSV"

            match Codec.decode Limits.MaximumResponseBytes ExportTransport.failure revokedBytes with
            | Ok(ExportFailure.Rejected _) -> ()
            | value -> failtestf "Expected current-rights refusal: %A" value

            Expect.equal reads 2 "Rights rechecked on each page"

            Expect.equal
                (List.ofSeq observed)
                [ 1L; 1L ]
                "One outer lease, no nested per-page HTTP admission"

            inject <- false

            for ordinal, role in [ 60003, Role.CaseHandler; 60004, Role.PaymentRecorder ] do
                let! reply =
                    grant
                        service
                        (id fixture ordinal)
                        principal
                        {
                            Role = role
                            Scope = GrantTarget.Installation
                        }
                        true

                acceptedPeople reply

            inject <- true
            reads <- 0
            observed.Clear()

            afterFirst <-
                fun () ->
                    task {
                        use! connection = database.OwnerSource.OpenConnectionAsync()

                        let! _ =
                            DatabaseSession.execute
                                connection
                                "ALTER TABLE claimgrind.cases RENAME TO csv_cases_failure"
                                [||]
                                token

                        return ()
                    }

            try
                use! failed =
                    host.CallResponse(
                        ExportTransport.token,
                        Codec.encode ExportTransport.request (ExportSelection.Cases filter),
                        credential
                    )

                let! failedBytes = failed.Content.ReadAsByteArrayAsync()

                Expect.equal
                    (nonNull failed.Content.Headers.ContentType).MediaType
                    "application/json"
                    "Late provider failure emits no successful partial CSV"

                match
                    Codec.decode Limits.MaximumResponseBytes ExportTransport.failure failedBytes
                with
                | Ok(ExportFailure.Failed CoreFault.SchemaMismatch) -> ()
                | value -> failtestf "Expected actual late provider failure: %A" value
            finally
                inject <- false
                use connection = database.OwnerSource.OpenConnection()

                DatabaseSession.execute
                    connection
                    "ALTER TABLE claimgrind.csv_cases_failure RENAME TO cases"
                    [||]
                    token
                |> _.GetAwaiter().GetResult()
                |> ignore

            Expect.equal reads 2 "Second core snapshot encountered the provider failure"

            Expect.equal
                (List.ofSeq observed)
                [ 1L; 1L ]
                "Cleanup preserves the single outer read lease"

            let! steward =
                grant
                    service
                    (id fixture 60005)
                    principal
                    {
                        Role = Role.DataSteward
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople steward
            inject <- true
            reads <- 0
            let! beforeErasure = trail "EXPORT"

            afterFirst <-
                fun () ->
                    task {
                        let! erased =
                            ApprovedService.executeSubmission
                                service
                                (request fixture 60006 "CSV-002" 1L "case.erase" Map.empty)
                                token

                        accepted erased |> ignore
                    }

            use! withheld =
                host.CallResponse(
                    ExportTransport.token,
                    Codec.encode ExportTransport.request (ExportSelection.Cases filter),
                    credential
                )

            let! withheldBytes = withheld.Content.ReadAsByteArrayAsync()

            match
                Codec.decode Limits.MaximumResponseBytes ExportTransport.failure withheldBytes
            with
            | Ok(ExportFailure.Rejected _) -> ()
            | value ->
                failtestf
                    "The release snapshot must refuse earlier retained bytes after erasure: %A"
                    value

            Expect.equal reads 2 "Preparation and release each consume one whole snapshot"
            let! afterErasure = trail "EXPORT"

            Expect.equal
                afterErasure.Length
                beforeErasure.Length
                "A rejected release creates no success audit"

            inject <- false

            for number, caseName, policy in
                [
                    61001, "MEMBER-A", "synthetic-equal-membership"
                    61002, "MEMBER-B", "synthetic-unselected-member"
                ] do
                let! opened =
                    ApprovedService.executeSubmission
                        service
                        (request
                            fixture
                            number
                            caseName
                            0L
                            "case.open"
                            (Map.ofList
                                [
                                    Submissions.field BusinessField.PolicyNumber,
                                    SubmissionValue.Text policy
                                ]))
                        token

                accepted opened |> ignore

            let aggregate =
                ExportSelection.CaseSummary
                    {
                        Filter =
                            { filter with
                                Text = Some "synthetic-equal-membership"
                            }
                        GroupBy = None
                    }

            let callAggregate () =
                host.CallResponse(
                    ExportTransport.token,
                    Codec.encode ExportTransport.request aggregate,
                    credential
                )

            use! saved = callAggregate ()
            let! original = saved.Content.ReadAsByteArrayAsync()

            Expect.equal
                (nonNull saved.Content.Headers.ContentType).MediaType
                "text/csv"
                "Initial authorized aggregate"

            Expect.stringContains
                (Encoding.UTF8.GetString original)
                "ALL_CASES,1"
                "The report counts one contributor"

            afterFirst <-
                fun () ->
                    task {
                        for number, caseName, policy in
                            [
                                61003, "MEMBER-A", "synthetic-unselected-member"
                                61004, "MEMBER-B", "synthetic-equal-membership"
                            ] do
                            let! changed =
                                ApprovedService.executeSubmission
                                    service
                                    (request
                                        fixture
                                        number
                                        caseName
                                        1L
                                        "case.amendRegistration"
                                        (Map.ofList
                                            [
                                                Submissions.field BusinessField.PolicyNumber,
                                                SubmissionValue.Text policy
                                            ]))
                                    token

                            accepted changed |> ignore
                    }

            inject <- true
            reads <- 0
            use! swapped = callAggregate ()
            let! swappedBytes = swapped.Content.ReadAsByteArrayAsync()

            match Codec.decode Limits.MaximumResponseBytes ExportTransport.failure swappedBytes with
            | Ok(ExportFailure.Rejected _) -> ()
            | result ->
                failtestf "Identical aggregate bytes with a new member must be refused: %A" result

            Expect.equal reads 2 "The same-cut aggregate control traverses two observations"
            inject <- false

            use! final = callAggregate ()
            let! finalBytes = final.Content.ReadAsByteArrayAsync()
            Expect.equal finalBytes original "The newly authorized aggregate bytes are identical"

            afterFirst <-
                fun () ->
                    task {
                        let command =
                            request
                                fixture
                                61006
                                "MEMBER-B"
                                2L
                                "case.amendRegistration"
                                (Map.ofList
                                    [
                                        Submissions.field BusinessField.ClaimedAmount,
                                        SubmissionValue.Text "123"
                                        Submissions.field BusinessField.ClaimedCurrency,
                                        SubmissionValue.Text "EUR"
                                    ])

                        let! changed = ApprovedService.executeSubmission service command token
                        accepted changed |> ignore
                    }

            inject <- true
            reads <- 0
            use! changed = callAggregate ()
            let! changedBytes = changed.Content.ReadAsByteArrayAsync()

            match Codec.decode Limits.MaximumResponseBytes ExportTransport.failure changedBytes with
            | Ok(ExportFailure.Rejected _) -> ()
            | result ->
                failtestf "An aggregate value changed without changing membership: %A" result

            Expect.equal reads 2 "A value change is compared at the fresh cut"

            Expect.isNull
                changed.Content.Headers.ContentDisposition
                "No CSV headers escape on refusal"

            inject <- false

            use! current = callAggregate ()
            let! currentBytes = current.Content.ReadAsByteArrayAsync()

            Expect.stringContains
                (Encoding.UTF8.GetString currentBytes)
                "ALL_CASES,1,EUR,123"
                "Fresh authorized value and unchanged count"

            Expect.equal finalBytes original "Previously delivered output stays byte-identical"
            let unknown = CaseSelector.Id(CaseFixtures.caseId (id fixture 61005))

            use! denied =
                host.CallResponse(
                    ExportTransport.token,
                    Codec.encode
                        ExportTransport.request
                        (ExportSelection.Timeline { timeline with Target = unknown }),
                    credential
                )

            let! deniedBytes = denied.Content.ReadAsByteArrayAsync()

            match Codec.decode Limits.MaximumResponseBytes ExportTransport.failure deniedBytes with
            | Ok(ExportFailure.Rejected _) -> ()
            | result ->
                failtestf
                    "A denied timeline cannot escape the candidate into a raw audit write: %A"
                    result
        finally
            database.Fixture.Dispose()
    }

let private sendPage (host: TestServerFixture.Host) credential installation selection after =
    host.SendResponse(
        Net.Http.HttpMethod.Post,
        ExportTransport.path,
        Some(Codec.encode ExportTransport.request selection),
        [
            "Origin", (nonNull host.Client.BaseAddress).GetLeftPart(UriPartial.Authority)
            "X-ClaimGrind-Antiforgery", credential
            "ClaimGrind-Contract", ContractIdentity.value
            "ClaimGrind-Installation", (installation: Guid).ToString("D")
            ExportTransport.pageSizeHeader, "1"
            match after with
            | Some cursor -> ExportTransport.afterHeader, cursor
            | None -> ()
        ]
    )

let private readCsvPage (response: Net.Http.HttpResponseMessage) =
    task {
        Expect.equal response.StatusCode Net.HttpStatusCode.OK "CSV page HTTP status"

        Expect.equal
            (nonNull response.Content.Headers.ContentType).MediaType
            "text/csv"
            "CSV success"

        let! bytes = response.Content.ReadAsByteArrayAsync()

        Expect.equal
            response.Content.Headers.ContentLength
            (Nullable(int64 bytes.Length))
            "Exact byte length"

        let next =
            match response.Headers.TryGetValues ExportTransport.nextHeader with
            | true, values -> Some(Seq.exactlyOne (nonNull values))
            | _ -> None

        Expect.equal
            (response.Headers.GetValues("ClaimGrind-Export-Complete") |> Seq.exactlyOne)
            (if next.IsSome then "false" else "true")
            "A successful page states whether the traversal is complete"

        return Encoding.UTF8.GetString bytes, next
    }

let private walkCsv (send: string option -> Task<Net.Http.HttpResponseMessage>) =
    let rec walk cursor (pages: string list) =
        task {
            use! response = send cursor
            let! text, next = readCsvPage response

            match next with
            | None -> return List.rev (text :: pages)
            | Some next ->
                Expect.isLessThan pages.Length 10 "The fixture has a small bounded traversal"
                return! walk (Some next) (text :: pages)
        }

    walk None []

let private expectChanged (response: Net.Http.HttpResponseMessage) =
    task {
        Expect.equal
            (nonNull response.Content.Headers.ContentType).MediaType
            "application/json"
            "No partial CSV"

        Expect.isNull response.Content.Headers.ContentDisposition "No download filename on refusal"

        Expect.isFalse
            (response.Headers.Contains ExportTransport.completeHeader)
            "No completion claim"

        Expect.isFalse
            (response.Headers.Contains ExportTransport.nextHeader)
            "No continuation on refusal"

        let! bytes = response.Content.ReadAsByteArrayAsync()

        Expect.equal
            (Codec.decode Limits.MaximumResponseBytes ExportTransport.failure bytes)
            (Ok(ExportFailure.Rejected(HumanReplies.transferRejection Refusal.TraversalChanged)))
            "The changed traversal has a typed refusal"
    }

let private changingPagedExports () =
    task {
        let principal subject =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri subject
            |> Result.defaultWith (fun _ -> failtest "Synthetic principal")

        let! database = PostgresFixture.createFor (principal "synthetic-human")
        let fixture = database.Fixture

        try
            let! owner = caseWorker fixture
            do! TestServerFixture.waitForFreshBrowserProof database (principal "synthetic-human")

            use host =
                new TestServerFixture.Host(
                    true,
                    forActor = core fixture,
                    installationId = fixture.InstallationId,
                    sessions = TestServerFixture.sessionStore database
                )

            let! _ = host.LoginProtected()
            let! credential = host.Token()

            let send selection =
                sendPage host credential fixture.InstallationId selection

            let openCase number alias policy received money =
                let fields =
                    [
                        Submissions.field BusinessField.PolicyNumber, SubmissionValue.Text policy
                        if alias = "A" then
                            Submissions.field BusinessField.InsurerClaimReference,
                            SubmissionValue.Text "HIST-2017-001"
                        for date in Option.toList received do
                            Submissions.field BusinessField.ReceivedDate, SubmissionValue.Text date
                        for currency, amount in Option.toList money do
                            Submissions.field BusinessField.ClaimedCurrency,
                            SubmissionValue.Text currency

                            Submissions.field BusinessField.ClaimedAmount,
                            SubmissionValue.Text amount
                    ]
                    |> Map.ofList

                ApprovedService.executeSubmission
                    owner
                    (request fixture number alias 0L "case.open" fields)
                    token

            let wildcardText = "%_" + string (char 92)
            let literalPolicy = "MATRIX" + wildcardText

            for number, alias, policy, received, money in
                [
                    71001, "A", literalPolicy, Some "2018-01-10", Some("EUR", "0")
                    71002, "B", literalPolicy, Some "2018-02-28", Some("USD", "12")
                    71003, "C", literalPolicy, None, None
                    71004, "D", ("MATRIXxyz" + string (char 92)), Some "2018-01-01", None
                ] do
                let! opened = openCase number alias policy received money
                accepted opened |> ignore

            let addReminder number alias due =
                task {
                    let! created =
                        ApprovedService.executeSubmission
                            owner
                            (Submissions.create
                                "reminder.create"
                                (id fixture number)
                                (Binding.ReminderNew(caseTarget fixture alias))
                                (Submissions.reminderPlan ("MATRIX reminder " + alias) due))
                            token

                    accepted created |> ignore
                }

            do! addReminder 71011 "A" "2027-03-01"
            do! addReminder 71012 "B" "2027-04-01"

            let date value =
                CalendarDate.parse value |> Result.defaultWith (string >> failtest)

            let filter =
                { CaseListFilter.empty<string> with
                    Text = Some wildcardText
                    View = Some CaseView.All
                    Statuses = [ CaseStatus.Opened ]
                    Order = Some CaseListOrder.Received
                    Dates =
                        Map.ofList
                            [
                                CaseDateFilter.ReceivedFrom, date "2018-01-01"
                                CaseDateFilter.ReceivedThrough, date "2018-02-28"
                            ]
                }

            let cases = ExportSelection.Cases filter

            let reminders =
                ExportSelection.Reminders
                    { ReminderListRequest.empty with
                        Text = Some "MATRIX reminder"
                    }

            let summary grouping =
                ExportSelection.CaseSummary
                    {
                        Filter = filter
                        GroupBy = Some grouping
                    }

            let months = summary CaseGrouping.ReceivedMonth

            let firstCursor selection =
                task {
                    use! response = send selection None
                    let! _, next = readCsvPage response

                    return
                        next
                        |> Option.defaultWith (fun () ->
                            failtest "First page must have a continuation")
                }

            let! caseCursor = firstCursor cases
            let! reminderCursor = firstCursor reminders
            let! reportCursor = firstCursor months

            let! inserted =
                openCase 71005 "E" literalPolicy (Some "2018-01-01") (Some("EUR", "3"))

            accepted inserted |> ignore
            do! addReminder 71013 "E" "2027-02-01"

            for selection, cursor in
                [ cases, caseCursor; reminders, reminderCursor; months, reportCursor ] do
                use! response = send selection (Some cursor)
                do! expectChanged response

            let reference alias = issuedCaseReference fixture alias

            let caseId alias =
                match caseTarget fixture alias with
                | CaseSelector.Id id -> CaseId.format id
                | _ -> failtest "Expected a fixture Case ID"

            let identities (pages: string list) =
                pages
                |> String.concat ""
                |> fun text -> text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                |> Array.skip 1
                |> Array.map (fun row -> row.Split(',')[0])
                |> Array.toList

            let! freshCases = walkCsv (send cases)
            let! freshReminders = walkCsv (send reminders)
            let! freshMonths = walkCsv (send months)
            let freshIds = [ caseId "E"; caseId "A"; caseId "B" ]

            Expect.equal
                (identities freshCases)
                freshIds
                "The fresh case traversal includes the earlier insert"

            Expect.equal
                (identities freshReminders)
                freshIds
                "The fresh reminder traversal follows due order"

            Expect.equal
                (String.concat "" freshMonths
                 |> fun text ->
                     text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries) |> Array.skip 1)
                [| "2018-01,2,EUR,3,2,,,,"; "2018-02,1,USD,12,1,,,," |]
                "Fresh CSV includes both months and independently expected totals"

            let listPayload filter =
                Api.caseList.Input.Write
                    {
                        Filter = filter
                        Traversal = None
                        Page = { Limit = 10; AfterCursor = None }
                    }
                |> WireWriter.bytes

            let listJson representation filter =
                task {
                    use! response =
                        host.CallResponse(
                            Api.caseList.Token,
                            listPayload filter,
                            credential,
                            representation = representation
                        )

                    let! bytes = response.Content.ReadAsByteArrayAsync()
                    use json = Text.Json.JsonDocument.Parse(ReadOnlyMemory<byte> bytes)
                    let outcome = json.RootElement.GetProperty("outcome")

                    Expect.equal
                        (outcome.GetProperty("kind").GetString())
                        "SUCCEEDED"
                        "Authenticated read"

                    return outcome.Clone()
                }

            let reminderIds =
                String.concat "" freshReminders
                |> fun text -> text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries)
                |> Array.skip 1
                |> Array.map (fun row -> row.Split(',')[2])
                |> Array.toList

            let expectedReminderIds =
                [ 71013; 71011; 71012 ]
                |> List.map (fun number -> (id fixture number).ToString("D"))

            Expect.equal
                reminderIds
                expectedReminderIds
                "The fresh reminder traversal includes the earlier reminder"

            let! data = listJson Representation.Data filter
            let payload = data.GetProperty("data")

            let ids =
                payload.GetProperty("items").EnumerateArray()
                |> Seq.map (fun item -> nonNull (item.GetProperty("caseId").GetString()))
                |> Seq.toList

            Expect.equal ids freshIds "DATA list and paged CSV agree with the fixed IDs"

            let all =
                payload.GetProperty("viewCounts").EnumerateArray()
                |> Seq.find (fun item -> item.GetProperty("view").GetString() = "ALL")

            let! unsearched = listJson Representation.Data { filter with Text = None }

            let unsearchedCases =
                unsearched.GetProperty("data").GetProperty("items").GetArrayLength()

            Expect.isGreaterThan
                unsearchedCases
                ids.Length
                "The search text narrows the list itself"

            Expect.equal
                (all.GetProperty("count").GetInt32())
                unsearchedCases
                "The ALL count is at case grain and counts the view without the search text"

            let! exact =
                listJson
                    Representation.Human
                    { filter with
                        Text = Some(reference "C")
                    }

            let exactJson = exact.GetProperty("document").GetRawText()

            Expect.stringContains
                exactJson
                (caseId "C")
                "Issued reference opens even when the date filter excludes its row"

            let! historic =
                listJson
                    Representation.Data
                    { CaseListFilter.empty<string> with
                        Text = Some "HIST-2017-001"
                    }

            let historic = historic.GetProperty("data")

            Expect.equal
                (historic.GetProperty("items").GetArrayLength())
                1
                "External reference remains searchable"

            Expect.equal
                (historic.GetProperty("exactReference").ValueKind)
                Text.Json.JsonValueKind.Null
                "External reference is never an exact case match"

            let! movingCursor = firstCursor cases

            let changeCase number alias revision field value =
                ApprovedService.executeSubmission
                    owner
                    (request
                        fixture
                        number
                        alias
                        revision
                        "case.amendRegistration"
                        (Map.ofList [ Submissions.field field, SubmissionValue.Text value ]))
                    token

            let! moved = changeCase 71030 "B" 1L BusinessField.ReceivedDate "2018-01-02"
            accepted moved |> ignore
            use! reordered = send cases (Some movingCursor)
            do! expectChanged reordered
            let! afterMove = walkCsv (send cases)

            Expect.equal
                (identities afterMove)
                [ caseId "E"; caseId "B"; caseId "A" ]
                "Only the order changed"

            // Separate currency rows still supply a continuation when all cases share a month.
            let! contributingCursor = firstCursor months

            let! updated =
                ApprovedService.executeSubmission
                    owner
                    (request
                        fixture
                        71031
                        "B"
                        2L
                        "case.amendRegistration"
                        (Map.ofList
                            [
                                Submissions.field BusinessField.ClaimedAmount,
                                SubmissionValue.Text "17"
                                Submissions.field BusinessField.ClaimedCurrency,
                                SubmissionValue.Text "USD"
                            ]))
                    token

            accepted updated |> ignore
            use! changedTotal = send months (Some contributingCursor)
            do! expectChanged changedTotal
            let! afterContribution = walkCsv (send months)

            Expect.stringContains
                (String.concat "" afterContribution)
                "2018-01,3,USD,17,1,,,,"
                "New amount at the same group position"

            let actor = CaseFixtures.actorId (id fixture 1) |> ActorId.format

            for number, alias in [ 71040, "A"; 71041, "B"; 71042, "E" ] do
                let! assigned =
                    ApprovedService.executeSubmission
                        owner
                        (Submissions.createRaw
                            "work.update"
                            (id fixture number)
                            (OperationBinding.Work(caseTarget fixture alias, 0L))
                            (Submissions.work
                                {
                                    Responsible = WorkValue.Set actor
                                    Summary = WorkValue.Keep
                                }))
                        token

                accepted assigned |> ignore

            let responsible = summary CaseGrouping.Responsible
            let! captionCursor = firstCursor responsible

            let! rename =
                personSubmission
                    fixture.Store
                    (id fixture 71043)
                    fixture.Owner
                    None
                    "people.setProfile"
                    (Submissions.profile
                        { DomainInputs.ownerProfile with
                            DisplayName = "Matrix renamed account"
                        })

            let! renamed = ApprovedService.executeSubmission owner rename token
            acceptedPeople renamed
            use! changedCaption = send responsible (Some captionCursor)
            do! expectChanged changedCaption
            let! afterCaption = walkCsv (send responsible)

            Expect.equal
                (identities afterCaption)
                [ actor; actor ]
                "Report CSV retains the stable group key"

            let summaryInput =
                Api.caseSummary.Input.Write
                    {
                        Selection =
                            {
                                Filter = filter
                                GroupBy = Some CaseGrouping.Responsible
                            }
                        Page = { Limit = 10; AfterCursor = None }
                    }
                |> WireWriter.bytes

            use! freshCaption =
                host.CallResponse(
                    Api.caseSummary.Token,
                    summaryInput,
                    credential,
                    representation = Representation.Human
                )

            let! caption = freshCaption.Content.ReadAsStringAsync()

            Expect.stringContains
                caption
                "Matrix renamed account"
                "Fresh HUMAN report displays the current caption"

            let reader = principal "csv-matrix-reader"

            let! register =
                personSubmission
                    fixture.Store
                    (id fixture 71050)
                    reader
                    None
                    "people.register"
                    (Map.fold
                        (fun values key value -> Map.add key value values)
                        (Submissions.principal reader)
                        (Submissions.profile DomainInputs.actorProfile))

            let! registered = ApprovedService.executeSubmission owner register token
            acceptedPeople registered

            let changeGrant operation alias active =
                task {
                    let! result =
                        grant
                            owner
                            (id fixture operation)
                            reader
                            {
                                Role = Role.CaseReader
                                Scope = caseGrant fixture alias
                            }
                            active

                    acceptedPeople result
                }

            do! changeGrant 71051 "A" true
            do! changeGrant 71052 "B" true
            do! TestServerFixture.waitForFreshBrowserProof database reader

            use scopedHost =
                new TestServerFixture.Host(
                    true,
                    forActor = core fixture,
                    installationId = fixture.InstallationId,
                    sessions = TestServerFixture.sessionStore database
                )

            let! _ =
                scopedHost.Send(
                    Net.Http.HttpMethod.Post,
                    "/__test/login?protected=true&subject=csv-matrix-reader",
                    None,
                    []
                )

            let! scopedCredential = scopedHost.Token()
            let scoped = sendPage scopedHost scopedCredential fixture.InstallationId cases
            let! allowed = walkCsv scoped

            Expect.equal
                (identities allowed)
                [ caseId "B"; caseId "A" ]
                "A scoped reader cannot see the third case"

            use! allowedFirst = scoped None
            let! _, allowedCursor = readCsvPage allowedFirst
            Expect.isSome allowedCursor "Reader can initially continue"

            do! changeGrant 71053 "A" false
            use! revoked = scoped allowedCursor
            do! expectChanged revoked
            let! afterRevocation = walkCsv scoped

            Expect.equal
                (identities afterRevocation)
                [ caseId "B" ]
                "Fresh export discloses only current access"

            do! changeGrant 71056 "A" true
            use! beforeGrant = scoped None
            let! _, priorScope = readCsvPage beforeGrant
            Expect.isSome priorScope "There is another page before expanding access"

            do! changeGrant 71057 "E" true
            use! expanded = scoped priorScope
            do! expectChanged expanded
            let! afterGrant = walkCsv scoped

            Expect.equal
                (identities afterGrant)
                [ caseId "E"; caseId "B"; caseId "A" ]
                "A newly authorized case before the cursor appears on a fresh walk"

            let! steward =
                grant
                    owner
                    (id fixture 71054)
                    fixture.Owner
                    {
                        Role = Role.DataSteward
                        Scope = GrantTarget.Installation
                    }
                    true

            acceptedPeople steward

            let allCases = ExportSelection.Cases CaseListFilter.empty
            let! retainedCursor = firstCursor allCases

            let! erased =
                ApprovedService.executeSubmission
                    owner
                    (request fixture 71055 "A" 1L "case.erase" Map.empty)
                    token

            accepted erased |> ignore
            use! afterErasure = send allCases (Some retainedCursor)
            do! expectChanged afterErasure
            let! current = walkCsv (send allCases)

            Expect.contains
                (identities current)
                (caseId "A")
                "The erased case keeps its reference position and ID"
        finally
            fixture.Dispose()
    }

let private caseExportWitnessCounts () =
    task {
        let principal =
            PrincipalKey.human TestServerFixture.oidc.Issuer.AbsoluteUri "synthetic-human"
            |> Result.defaultWith (fun _ -> failtest "Synthetic principal")

        let! database = PostgresFixture.createForWithStatementCounts principal
        let fixture = database.Fixture

        try
            let! owner = caseWorker fixture

            let openCase (number: int) (policy: string) : Task<unit> =
                task {
                    let! reply =
                        ApprovedService.executeSubmission
                            owner
                            (request
                                fixture
                                number
                                policy
                                0L
                                "case.open"
                                (Map.ofList
                                    [
                                        Submissions.field BusinessField.PolicyNumber,
                                        SubmissionValue.Text policy
                                    ]))
                            token

                    accepted reply |> ignore
                }

            for number in [ 1; 2; 3; 4 ] do
                do! openCase (81000 + number) $"witness-selection-{number}"

            do! TestServerFixture.waitForFreshBrowserProof database principal

            let mutable afterPreparation: (unit -> Task<unit>) option = None

            let decorate (store: IStore) =
                { new IStore with
                    member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)
                    member _.KeyAttachment attachment = store.KeyAttachment attachment
                    member _.Context query = store.Context query
                    member _.Write operation = store.Write operation

                    member _.Read operation =
                        task {
                            let! result = store.Read operation

                            match afterPreparation with
                            | Some write ->
                                afterPreparation <- None
                                do! write ()
                            | None -> ()

                            return result
                        }
                }

            use host =
                new TestServerFixture.Host(
                    true,
                    forActor =
                        (fun principal -> core fixture principal |> Service.mapStore decorate),
                    installationId = fixture.InstallationId,
                    sessions = TestServerFixture.sessionStore database
                )

            let! _ = host.LoginProtected()
            let! credential = host.Token()

            let selection =
                ExportSelection.Cases
                    { CaseListFilter.empty with
                        Text = Some "witness-selection"
                        Order = Some CaseListOrder.Reference
                    }

            let send = sendPage host credential fixture.InstallationId selection
            use! observer = database.SuperuserSource.OpenConnectionAsync(token)

            let! _ =
                DatabaseSession.execute observer "CREATE EXTENSION pg_stat_statements" [||] token

            let counts () =
                task {
                    let! rows =
                        DatabaseSession.rows
                            observer
                            "SELECT coalesce(sum(calls),0)::bigint, coalesce(sum(rows),0)::bigint FROM public.pg_stat_statements WHERE query LIKE $1"
                            [|
                                box
                                    "SELECT jsonb_build_array(c.case_id,upper(c.case_reference%FROM claimgrind.cases c WHERE%ORDER BY c.case_id"
                            |]
                            token

                    let row = List.exactlyOne rows
                    return DatabaseSession.value<int64> 0 row, DatabaseSession.value<int64> 1 row
                }

            let! stable = walkCsv send
            Expect.hasLength stable 4 "The HTTP export traverses four one-row pages"
            let! stableCounts = counts ()

            Expect.equal
                stableCounts
                (2L, 8L)
                "A stable export scans the selection during first-page preparation and release only"

            let mutable writes = 0

            let interfering (after: string option) =
                task {
                    if after.IsSome then
                        writes <- writes + 1
                        do! openCase (82000 + writes) $"unrelated-policy-{writes}"

                    return! send after
                }

            let! changing = walkCsv interfering
            Expect.equal writes 3 "Every continuation follows an unrelated ledger write"
            Expect.equal changing stable "Unrelated writes preserve the selected CSV and its order"

            let workSince (calls: int64, rows: int64) =
                task {
                    let! currentCalls, currentRows = counts ()
                    return currentCalls - calls, currentRows - rows
                }

            let! changingWork = workSince stableCounts

            Expect.equal
                changingWork
                (5L, 20L)
                "Only preparation rescans when an old cursor is observed on the same newer generation at release"

            use! first = send None
            let! _, cursor = readCsvPage first
            Expect.isSome cursor "The first page supplies a continuation"

            let! released =
                DatabaseSession.rows
                    observer
                    "SELECT actor_id FROM claimgrind.disclosure_trail WHERE kind='EXPORT' AND outcome='SUCCEEDED' ORDER BY id DESC LIMIT 1"
                    [||]
                    token

            Expect.equal
                (first.Headers.GetValues ExportTransport.requesterHeader |> Seq.exactlyOne)
                ((DatabaseSession.value<Guid> 0 (List.exactlyOne released)).ToString "D")
                "The file names the person whose export the trail records"

            do! openCase 83000 "unrelated-before-preparation"

            let continueAcrossWrite (write: unit -> Task<unit>) =
                task {
                    let! start = counts ()

                    afterPreparation <-
                        Some(fun () ->
                            task {
                                let! preparedWork = workSince start

                                Expect.equal
                                    preparedWork
                                    (1L, 4L)
                                    "The write occurs after the stale continuation has prepared and recounted"

                                do! write ()
                            })

                    return! send cursor
                }

            let! beforeUnrelated = counts ()

            use! unrelated =
                continueAcrossWrite (fun () -> openCase 83001 "unrelated-before-release")

            let! page, _ = readCsvPage unrelated
            Expect.equal page stable[1] "A second unrelated generation still releases the same page"
            let! unrelatedWork = workSince beforeUnrelated

            Expect.equal
                unrelatedWork
                (2L, 8L)
                "A new generation at release forces a second full witness read"

            let amendPage () =
                task {
                    let policy =
                        [ 1..4 ]
                        |> List.map (fun number -> $"witness-selection-{number}")
                        |> List.find (fun policy -> stable[1].Contains policy)

                    let! reply =
                        ApprovedService.executeSubmission
                            owner
                            (request
                                fixture
                                83002
                                policy
                                1L
                                "case.amendRegistration"
                                (Map.ofList
                                    [
                                        Submissions.field BusinessField.PolicyNumber,
                                        SubmissionValue.Text "witness-selection-amended"
                                    ]))
                            token

                    accepted reply |> ignore
                }

            let! beforeAmendment = counts ()
            use! amended = continueAcrossWrite amendPage
            do! expectChanged amended
            let! amendedWork = workSince beforeAmendment

            Expect.equal
                amendedWork
                (2L, 8L)
                "A fresh page manifest detects changed CSV with the same membership and order"

            let! beforeSelected = counts ()

            use! selected =
                continueAcrossWrite (fun () -> openCase 83003 "witness-selection-before-release")

            do! expectChanged selected
            let! selectedWork = workSince beforeSelected

            Expect.equal
                selectedWork
                (2L, 9L)
                "The release witness includes the newly selected case"

            let! trail =
                DatabaseSession.rows
                    observer
                    "SELECT outcome,export_row_count FROM claimgrind.disclosure_trail WHERE kind='EXPORT' ORDER BY id DESC LIMIT 1"
                    [||]
                    token

            let recorded = List.exactlyOne trail

            Expect.equal
                (DatabaseSession.value<string> 0 recorded)
                "REFUSED"
                "The denied page records a durable redacted export"

            Expect.isNone
                (DatabaseSession.optional<int> 1 recorded)
                "The refusal records no successful export row count"
        finally
            fixture.Dispose()
    }

[<Tests>]
let tests =
    testList
        "CSV host"
        [
            testCaseAsync
                "real bounded CSV export host matches four multi-page formats and refuses late failures atomically"
                (async { do! qualify () |> Async.AwaitTask })
            testCaseAsync
                "paged case CSV counts witness work through the HTTP export"
                (async { do! caseExportWitnessCounts () |> Async.AwaitTask })
            testCaseAsync
                "paged CSV rejects insertions before the cursor, order, amounts, captions, access changes and erasure"
                (async { do! changingPagedExports () |> Async.AwaitTask })
        ]
