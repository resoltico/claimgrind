module ClaimGrind.IntegrationTests.ReadApprovalTests

open System
open System.Collections.Concurrent
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Application.Storage
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures

let private token = System.Threading.CancellationToken.None

let private everything: DisclosureTrailRequest =
    {
        ActorId = None
        CaseId = None
        CaseReference = None
        Kind = None
        From = None
        Until = None
        FromDate = None
        ThroughDate = None
        AfterCursor = None
        Limit = 2
    }

/// The writer's clock, moved on by a time of the test's choice.
let private later (time: TimeSpan) =
    Service.mapStore (fun store ->
        { new IStore with
            member _.KeyAttachment attachment = store.KeyAttachment attachment
            member _.Context query = store.Context query
            member _.Write operation = store.Write operation
            member _.RecordDisclosure(event, token) = store.RecordDisclosure(event, token)

            member _.Read operation =
                store.Read
                    { operation with
                        Work =
                            fun tx ->
                                tx.ObservedAt <- tx.ObservedAt + time
                                operation.Work tx
                    }
        })

let private minutes (value: float) = TimeSpan.FromMinutes value

let private auditor fixture owner number principal =
    task {
        let! submission =
            personSubmission
                fixture.Store
                (id fixture number)
                principal
                None
                "people.admit"
                (Submissions.profile DomainInputs.actorProfile
                 |> Map.add
                     (Submissions.input InputTarget.Grants)
                     (SubmissionValue.Rows
                         [
                             Submissions.grant
                                 {
                                     Role = Role.Auditor
                                     Scope = GrantTarget.Installation
                                 }
                         ]))

        let! admitted = ApprovedService.executeSubmission owner submission token

        match admitted.Outcome with
        | ExecuteResult.Accepted _ -> return core fixture principal
        | other -> return failtestf "The auditor is admitted: %A" other
    }

let private required value =
    value |> Result.defaultWith (string >> failtest)

type private Reading =
    {
        Outcome: Outcome<DisclosureTrailPage>
        Proof: string option
        Events: (SecurityEvent * Guid option * ApprovalProblem option) list
    }

let private scenario run =
    task {
        let! database = PostgresFixture.create ()
        let fixture = database.Fixture

        use _owned =
            { new IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! owner = bootstrap fixture

        let! person =
            PrincipalKey.human "https://issuer.example/" "auditor"
            |> required
            |> auditor fixture owner 20

        let! colleague =
            PrincipalKey.human "https://issuer.example/" "colleague"
            |> required
            |> auditor fixture owner 21

        let! program =
            PrincipalKey.service "https://issuer.example/" "monitoring"
            |> required
            |> auditor fixture owner 22

        // Other tests in this process report to the same place; only these people count here.
        let! actors =
            task {
                let found = Collections.Generic.HashSet()

                for service in [ person; colleague; program ] do
                    match! Service.context service () token with
                    | Outcome.Succeeded(context: ContextReply) ->
                        found.Add
                            (RequesterState.activeScope context.Requester |> Option.get).ActorId
                        |> ignore
                    | other -> failtestf "The auditor is active: %A" other

                return found |> Seq.map ActorId.value |> Set.ofSeq
            }

        let observed = ConcurrentQueue()

        use _subscription =
            Runtime.subscribeSecurityEvents (fun value ->
                for detail in value.Details do
                    match detail with
                    | SecurityEventDetail.Approval(ApprovedRequest.Read(approval, query),
                                                   actor,
                                                   problem) when Set.contains actor actors ->
                        Expect.equal query QueryTaskId.DisclosureTrail "The one protected read"
                        observed.Enqueue(value.Event, approval, problem)
                    | _ -> ())

        let read after service approval (id, proof) request =
            task {
                observed.Clear()
                let mutable proved = None

                let! outcome =
                    Service.disclosureTrail
                        (service
                         |> later after
                         |> Service.withApproval approval
                         |> Service.withReadApproval
                             {
                                 Id = id
                                 Proof = proof
                                 Proved = fun value -> proved <- Some value
                             })
                        request
                        token

                return
                    {
                        Outcome = outcome
                        Proof = proved
                        Events = observed.ToArray() |> Array.toList
                    }
            }

        do!
            run
                {|
                    Person = person
                    Colleague = colleague
                    Program = program
                    Read = read
                |}
    }

let private page name reading =
    match reading.Outcome with
    | Outcome.Succeeded value -> value
    | other -> failtestf "%s: %A" name other

let private refused name events reading =
    match reading.Outcome with
    | Outcome.Rejected Refusal.ApprovalRequired -> ()
    | other -> failtestf "%s: %A" name other

    Expect.isNone reading.Proof $"{name}: no proof"
    Expect.equal reading.Events events $"{name}: what the log says"

let private approvalLasts () =
    scenario (fun fixture ->
        task {
            let now = DateTimeOffset.UtcNow
            let id = Guid.NewGuid()
            let person = fixture.Person
            let approval = ApprovedService.trailApprovalAt now person id everything
            let read after = fixture.Read after person
            let missing = PresentedApproval.Missing

            let! unasked = read TimeSpan.Zero missing (None, None) everything
            refused "Without an approval" [] unasked

            let! first = read TimeSpan.Zero approval (Some id, None) everything
            let firstPage = page "An approval opens the first page" first
            let proof = first.Proof

            Expect.isSome proof "It leaves a proof"
            Expect.equal first.Events [ SecurityEvent.ApprovalUsed, Some id, None ] "Used once"
            Expect.isSome firstPage.NextCursor "The fixture fills more than one page"

            // The page renews itself, and the approval itself is over after five minutes.
            let! renewed = read (minutes 6.) missing (None, proof) everything
            page "Page 1 again after 6 minutes" renewed |> ignore
            Expect.equal renewed.Proof proof "The end does not move"
            Expect.isEmpty renewed.Events "Reading on reports nothing"

            let next =
                { everything with
                    AfterCursor = firstPage.NextCursor
                }

            let! second = read (minutes 20.) missing (None, proof) next
            page "The next page with the proof" second |> ignore

            // The same approval may be used again within its five minutes and gives no more time.
            let! again = read (minutes 4.) approval (Some id, None) everything
            page "The approval once more" again |> ignore
            Expect.equal again.Proof proof "Both proofs end at the same moment"

            let! last = read (minutes 29.5) missing (None, renewed.Proof) everything
            page "Shortly before the end" last |> ignore

            for name, request in [ "Page 1", everything; "The next page", next ] do
                let! ended = read (minutes 30.1) missing (None, proof) request
                refused $"{name} after 30 minutes" [] ended

            let! unproven = read TimeSpan.Zero missing (None, None) next
            refused "A cursor without a proof" [] unproven

            // A new approval goes on at the old cursor.
            let reach service approval ids after =
                task {
                    let mutable cursor = after
                    let rows = Collections.Generic.List()
                    let mutable running = true

                    while running do
                        let! reading =
                            fixture.Read
                                (minutes 31.)
                                service
                                approval
                                ids
                                { everything with AfterCursor = cursor }

                        let value = page "The rest" reading
                        rows.AddRange(value.Items |> List.map _.Id)
                        cursor <- value.NextCursor
                        running <- cursor.IsSome

                    return List.ofSeq rows
                }

            let renewal = Guid.NewGuid()

            let continued =
                ApprovedService.trailApprovalAt (now + minutes 31.) person renewal everything

            let! rest = reach person continued (Some renewal, None) firstPage.NextCursor
            let first = firstPage.Items |> List.map _.Id
            let highest = List.max first

            Expect.equal
                (first @ rest)
                [ highest .. -1L .. 1L ]
                "No row is lost or repeated, although the reads add rows of their own"
        })

let private approvalFits () =
    scenario (fun fixture ->
        task {
            let now = DateTimeOffset.UtcNow
            let id = Guid.NewGuid()
            let person = fixture.Person
            let missing = PresentedApproval.Missing

            let filtered =
                { everything with
                    Kind = Some DisclosureKind.TrailRead
                }

            let approve request =
                ApprovedService.trailApprovalAt now person id request

            let! proved =
                fixture.Read TimeSpan.Zero person (approve everything) (Some id, None) everything

            let proof = proved.Proof |> Option.get

            let unverified =
                [ SecurityEvent.ApprovalRefused, None, Some ApprovalProblem.Unverified ]

            let seconds, check =
                match proof.Split '.' with
                | [| seconds; check |] -> int64 seconds, check
                | _ -> failtestf "An end and its check: %s" proof

            for name, service, request, proof in
                [
                    "The proof with other filters", person, filtered, proof
                    "Another person's proof", fixture.Colleague, everything, proof
                    "A later end", person, everything, $"{seconds + 60L}.{check}"
                    "No check", person, everything, string seconds
                    "Another check",
                    person,
                    everything,
                    string seconds + "." + String.replicate 43 "A"
                    // An export's check is hexadecimal and has another key.
                    "An export's check",
                    person,
                    everything,
                    string seconds + "." + String.replicate 64 "0"
                    "An end that is no number", person, everything, $"-{seconds}.{check}"
                ] do
                let! reading =
                    fixture.Read TimeSpan.Zero service missing (None, Some proof) request

                refused name unverified reading

            // The check is right, but no sign-in could have given this much time.
            let! ahead = fixture.Read (minutes -5.) person missing (None, Some proof) everything
            refused "More than 30 minutes ahead" unverified ahead

            let otherRequest given =
                [ SecurityEvent.ApprovalRefused, given, Some ApprovalProblem.OtherRequest ]

            let! otherFilters =
                fixture.Read TimeSpan.Zero person (approve everything) (Some id, None) filtered

            refused "An approval of other filters" (otherRequest (Some id)) otherFilters

            let other = Guid.NewGuid()

            let! otherId =
                fixture.Read
                    TimeSpan.Zero
                    person
                    (approve everything)
                    (Some other, None)
                    everything

            refused "Under another ID" (otherRequest (Some other)) otherId

            let! nameless =
                fixture.Read TimeSpan.Zero person (approve everything) (None, None) everything

            refused "Without its ID" (otherRequest None) nameless

            let! expired =
                fixture.Read (minutes 5.1) person (approve everything) (Some id, None) everything

            refused
                "After five minutes"
                [ SecurityEvent.ApprovalRefused, Some id, Some ApprovalProblem.Expired ]
                expired

            let! replaced =
                fixture.Read TimeSpan.Zero person (approve filtered) (Some id, Some proof) filtered

            page "A new approval beside a proof that no longer fits" replaced |> ignore

            // Another refusal comes first, so nobody signs in for nothing.
            for request, name in
                [
                    { everything with Limit = 0 }, "a page size"
                    { everything with
                        AfterCursor = Some "x"
                    },
                    "a cursor"
                ] do
                let! reading = fixture.Read TimeSpan.Zero person missing (None, None) request

                match reading.Outcome with
                | Outcome.Rejected Refusal.ApprovalRequired -> failtestf "First comes %s" name
                | Outcome.Rejected _ -> ()
                | other -> failtestf "%s is refused: %A" name other
        })

let private onlyPeople () =
    scenario (fun fixture ->
        task {
            let program = fixture.Program
            let id = Guid.NewGuid()
            let missing = PresentedApproval.Missing

            for name, approval, ids in
                [
                    "without an approval", missing, (None, None)
                    "with a bad proof", missing, (None, Some "1.x")
                    "with a bad approval",
                    PresentedApproval.Unusable ApprovalProblem.Unverified,
                    (Some id, None)
                    "with a good approval",
                    ApprovedService.trailApprovalAt DateTimeOffset.UtcNow program id everything,
                    (Some id, None)
                ] do
                let! reading = fixture.Read TimeSpan.Zero program approval ids everything
                page $"A service account reads {name}" reading |> ignore
                Expect.isNone reading.Proof $"{name}: it gets no proof"
                Expect.isEmpty reading.Events $"{name}: nothing is reported"

            let! person =
                fixture.Read TimeSpan.Zero fixture.Person missing (None, None) everything

            refused "A person with the same role" [] person
        })

[<Tests>]
let tests =
    testList
        "the approval of the disclosure trail"
        [
            testCaseTask
                "lasts for every page until 30 minutes after the sign-in, and a new one goes on at the same place"
                approvalLasts
            testCaseTask "fits only its own person, filters, ID and time" approvalFits
            testCaseTask "is asked of people only" onlyPeople
        ]
