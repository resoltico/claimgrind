module ClaimGrind.IntegrationTests.ReviewedMutationTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Application
open ClaimGrind.Application.Administration
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.RecordFormat
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.VerificationSupport

let private acceptedChange service input =
    task {
        let! reply = ApprovedService.executeSubmission service input token

        match reply.Outcome with
        | ExecuteResult.Accepted receipt -> return receipt
        | other -> return failtestf "Expected accepted setup change: %A" other
    }

let private peopleRevisions (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let principal =
            PrincipalKey.human "https://review.example/" "person"
            |> Result.defaultWith (fun _ -> failtest "principal")

        let people number expected taskName values =
            let declaration =
                ClaimGrind.Domain.Tasks.Registry.findDeclaration (TaskId.ofLiteral taskName)
                |> Option.get

            let binding =
                OperationBinding.People(
                    (if declaration.Creates then None else Some(id fixture 10)),
                    expected
                )

            let authored =
                if declaration.Creates then
                    Map.fold
                        (fun result key value -> Map.add key value result)
                        values
                        (Submissions.principal principal)
                else
                    values

            Submissions.createRaw taskName (id fixture number) binding authored

        let profile name =
            {
                ActorProfileInput.DisplayName = name
                DigestEmail = None
                Contact = None
            }

        let grant =
            {
                GrantInput.Role = Role.CaseReader
                Scope = GrantTarget.Installation
            }

        let! _ =
            acceptedChange
                owner
                (people
                    (10)
                    (0L)
                    "people.admit"
                    (ClaimGrind.TestSupport.Submissions.profile (profile "Original")
                     |> Map.add
                         (TaskInputId.Target InputTarget.Grants)
                         (ClaimGrind.Application.Contracts.SubmissionValue.Rows(
                             ([ grant ]) |> List.map ClaimGrind.TestSupport.Submissions.grant
                         ))))

        let state () =
            task {
                let! value =
                    fixture.Store.Read
                        {
                            Work = (fun tx -> PersonAcquisition.principal tx principal)
                            Requester = ignore
                            CancellationToken = token
                        }

                return
                    value
                    |> Result.defaultWith (fun failure -> failtestf "Read: %A" failure)
                    |> Option.get
            }

        let! initial = state ()

        Expect.equal
            (Revision.value initial.Revision)
            1L
            "Admission's register/profile/grant effects advance once"

        let first =
            people
                (11)
                (1L)
                "people.setProfile"
                (ClaimGrind.TestSupport.Submissions.profile ((profile "First owner")))

        let! profileChanged = acceptedChange owner first

        for stale in
            [
                people
                    (12)
                    (1L)
                    "people.setProfile"
                    (ClaimGrind.TestSupport.Submissions.profile ((profile "Second owner")))
                people (13) (1L) "people.eraseProfile" (Map.empty)
                people (14) (1L) "people.disable" (Map.empty)
            ] do
            let! reply = ApprovedService.executeSubmission owner stale token

            Expect.equal
                reply.Outcome
                (ExecuteResult.Rejected(Refusal.People PeopleRefusal.ActorChanged))
                "Stale reviewed state cannot overwrite or erase newer content"

        let! current = state ()

        Expect.equal
            (current.Actor.Profile
             |> Option.map (fun value -> PartyName.format value.DisplayName))
            (Some "First owner")
            "New private profile survives stale erasure"

        let! _ = acceptedChange owner (people (15) (2L) "people.disable" (Map.empty))

        let! staleEnable =
            ApprovedService.executeSubmission
                owner
                (people (16) (2L) "people.enable" (Map.empty))
                token

        Expect.equal
            staleEnable.Outcome
            (ExecuteResult.Rejected(Refusal.People PeopleRefusal.ActorChanged))
            "Stale enable cannot undo a newer disable"

        let! _ = acceptedChange owner (people (17) (3L) "people.enable" (Map.empty))

        let! repeated =
            ApprovedService.executeSubmission
                owner
                (people (18) (4L) "people.grant" (ClaimGrind.TestSupport.Submissions.grant grant))
                token

        Expect.equal
            repeated.Outcome
            (ExecuteResult.Rejected Refusal.NoChanges)
            "Repeating the grant makes no change"

        let! afterRepeat = state ()

        Expect.equal
            (Revision.value afterRepeat.Revision)
            4L
            "A repeated grant leaves the revision unchanged"

        let! replay = ApprovedService.executeSubmission owner first token

        match replay.Outcome with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | other -> failtestf "Accepted retry precedes stale target checks: %A" other

        let! afterReplay = state ()

        Expect.equal
            afterReplay.Revision
            afterRepeat.Revision
            "Exact retry appends and advances nothing"

        let changed =
            people
                (11)
                (4L)
                "people.setProfile"
                (ClaimGrind.TestSupport.Submissions.profile ((profile "First owner")))

        let! conflict = ApprovedService.executeSubmission owner changed token

        Expect.equal
            conflict.Outcome
            (ExecuteResult.Rejected Refusal.IdempotencyConflict)
            "Changed reviewed basis changes canonical identity"

        let! _ =
            acceptedChange
                owner
                (people (20) (4L) "people.revoke" (ClaimGrind.TestSupport.Submissions.grant (grant)))

        let! staleGrant =
            ApprovedService.executeSubmission
                owner
                (people (21) (4L) "people.grant" (ClaimGrind.TestSupport.Submissions.grant (grant)))
                token

        Expect.equal
            staleGrant.Outcome
            (ExecuteResult.Rejected(Refusal.People PeopleRefusal.ActorChanged))
            "An old reviewed grant cannot undo a newer revocation"

        let! _ =
            acceptedChange
                owner
                (people (22) (5L) "people.grant" (ClaimGrind.TestSupport.Submissions.grant (grant)))

        let! _ = acceptedChange owner (people (19) (6L) "people.eraseProfile" (Map.empty))
        let! _ = verified database
        do! enterMaintenance database

        let! checkpoint =
            LedgerAdministration.head database.AdminSource database.MasterKey token

        let! rebuilt =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk rebuilt "Erased profiles rebuild from retained revision metadata"
        let! _ = verified database

        do!
            rewrite database profileChanged.Position.Sequence (fun retained ->
                match retained.Changes.Head.Value with
                | PartValue.Person { Profile = ProfileValue.Present None } -> ()
                | other -> failtestf "The negative requires unavailable private profile: %A" other

                let binding =
                    match retained.Root.Structure.Binding with
                    | Binding.People(id, _) -> Binding.People(id, CaseFixtures.revision 2L)
                    | _ -> failtest "Person binding required"

                rehashed
                    retained.Root.Header
                    retained.Root.Structure.Task
                    binding
                    retained.Root.Structure.Retained
                    retained.Root.Structure.Effects
                    retained.Root.Structure.Compartments)


        let! detected =
            Verification.verify
                database.AdminSource
                database.MasterKey
                None
                None
                System.DateTimeOffset.UtcNow
                token

        match detected with
        | VerificationResult.Diverged failure ->
            Expect.equal
                failure.Finding
                VerificationFinding.StateSequence
                "The common fold rejects the non-reproduced person decision"

            Expect.equal
                failure.Sequence
                (Some profileChanged.Position.Sequence)
                "The seeded changed binding is the first divergent root"
        | other -> failtestf "Seeded person decision was not detected: %A" other

        return ()
    }

let private familyReview (database: PostgresFixture.Database) =
    task {
        let fixture = database.Fixture
        let! owner = caseWorker fixture

        let! permission =
            grant
                owner
                (id fixture 29)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        match permission.Outcome with
        | ExecuteResult.Accepted _ -> ()
        | other -> failtestf "Steward setup: %A" other

        let! _ =
            acceptedChange
                owner
                (((request
                    (fixture)
                    (30)
                    ("FAMILY-REVIEW")
                    (0L)
                    "case.open"
                    (ClaimGrind.TestSupport.Submissions.fields (
                        RegistrationInput.values (registration)
                    )))))

        let target = caseTarget fixture "FAMILY-REVIEW"

        let review number =
            task {
                let! reply = Service.get owner { Target = target } token

                match reply with
                | Outcome.Succeeded current ->
                    return
                        (ClaimGrind.TestSupport.Submissions.createRaw
                            "case.erase"
                            (id fixture number)
                            (ClaimGrind.Application.Contracts.OperationBinding.Case(
                                (target),
                                (Revision.value current.Snapshot.Revision),
                                current.ErasureReviewToken
                            ))
                            (Map.empty))
                | other -> return failtestf "Review: %A" other
            }

        let invalidated number change =
            task {
                let! erase = review number
                let! _ = acceptedChange owner change
                let! stale = ApprovedService.executeSubmission owner erase token

                Expect.equal
                    stale.Outcome
                    (ExecuteResult.Rejected(Refusal.Case CaseRefusal.FamilyChanged))
                    "Every accepted child change invalidates the family review"
            }

        do!
            invalidated
                31
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "note.add"
                    (id fixture 32)
                    (ClaimGrind.Application.Contracts.OperationBinding.Note((target), None))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.NoteText,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text("Retained note")
                        ]))

        do!
            invalidated
                33
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "note.remove"
                    (id fixture 34)
                    (ClaimGrind.Application.Contracts.OperationBinding.Note(
                        (target),
                        Some((id fixture 32))
                    ))
                    (Map.empty))

        do!
            invalidated
                35
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 36)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (0L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Keep
                            Summary = WorkValue.Set "Retained work"
                        }
                    )))

        do!
            invalidated
                37
                ((ClaimGrind.TestSupport.Submissions.createRaw)
                    "work.update"
                    (id fixture 38)
                    (ClaimGrind.Application.Contracts.OperationBinding.Work((target), (1L)))
                    (ClaimGrind.TestSupport.Submissions.work (
                        {
                            Responsible = WorkValue.Keep
                            Summary = WorkValue.Clear
                        }
                    )))

        let plan = Submissions.reminderPlan "Follow up" "2026-01-01"

        let reminder number taskName selected values =
            Submissions.createRaw
                taskName
                (id fixture number)
                (OperationBinding.Reminder((target), selected))
                values

        do! invalidated 39 (reminder (40) "reminder.create" (None) (plan))

        do!
            invalidated
                41
                (reminder
                    (42)
                    "reminder.update"
                    (Some((id fixture 40), (1L)))
                    (Submissions.reminderPlan "Updated" "2026-01-01"))

        do!
            invalidated
                43
                (reminder (44) "reminder.complete" (Some((id fixture 40), (2L))) (Map.empty))

        do!
            invalidated
                45
                (reminder
                    (46)
                    "reminder.reopen"
                    (Some((id fixture 40), (3L)))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.ReminderDueDate,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text("2026-01-02")
                        ]))

        do!
            invalidated
                47
                (reminder (48) "reminder.cancel" (Some((id fixture 40), (4L))) (Map.empty))

        do!
            invalidated
                49
                (reminder
                    (50)
                    "reminder.reopen"
                    (Some((id fixture 40), (5L)))
                    (Map.ofList
                        [
                            TaskInputId.Target InputTarget.ReminderDueDate,
                            ClaimGrind.Application.Contracts.SubmissionValue.Text("2026-01-03")
                        ]))

        do!
            invalidated
                51
                (reminder (52) "reminder.completeAndPlanNext" (Some((id fixture 40), (6L))) (plan))

        let! erase = review 53

        let! _ =
            grant
                owner
                (id fixture 54)
                fixture.Owner
                {
                    Role = Role.Auditor
                    Scope = GrantTarget.Installation
                }
                true

        let! accepted = ApprovedService.executeSubmission owner erase token

        let erased =
            match accepted.Outcome with
            | ExecuteResult.Accepted receipt -> receipt
            | other -> failtestf "Unrelated People activity must not invalidate erasure: %A" other

        let! replayed = ApprovedService.executeSubmission owner erase token

        match replayed.Outcome with
        | ExecuteResult.AlreadyAccepted _ -> ()
        | other -> failtestf "Erased family exact retry resolves acceptance first: %A" other

        let changedBinding =
            match erase.Envelope.Binding with
            | OperationBinding.Case(target, revision, _) ->
                OperationBinding.Case(target, revision, Some "different-review")
            | _ -> failtest "Erasure binding required"

        let changedBasis =
            Submissions.createRaw
                (TaskId.token erase.Task)
                erase.OperationId
                changedBinding
                erase.Envelope.Inputs

        let! changed = ApprovedService.executeSubmission owner changedBasis token

        Expect.equal
            changed.Outcome
            (ExecuteResult.Rejected Refusal.IdempotencyConflict)
            "Changed family basis cannot reuse accepted operation identity"

        let! _ = verified database
        do! enterMaintenance database

        let! checkpoint =
            LedgerAdministration.head database.AdminSource database.MasterKey token

        let! rebuilt =
            ProjectionRebuild.rebuild
                database.AdminSource
                database.MasterKey
                checkpoint
                (MaintenanceHandle.create
                    1L
                    (System.Guid.Parse "10000000-0000-4000-8000-000000000099")
                 |> Option.get)
                token

        Expect.isOk rebuilt "Erased family rebuilds without private contents"
        let! _ = verified database

        do!
            rewrite database erased.Position.Sequence (fun retained ->
                let binding =
                    match retained.Root.Structure.Binding with
                    | Binding.CaseErase(target, revision, ErasureReview.Accepted(_, commitment)) ->
                        Binding.CaseErase(
                            target,
                            revision,
                            ErasureReview.Accepted(Sequence.first, commitment)
                        )
                    | _ -> failtest "Erasure binding required"

                rehashed
                    retained.Root.Header
                    retained.Root.Structure.Task
                    binding
                    retained.Root.Structure.Retained
                    retained.Root.Structure.Effects
                    retained.Root.Structure.Compartments)


        do! finding VerificationFinding.StateSequence database
        return ()
    }

[<Tests>]
let tests =
    testList
        "reviewed mutation preconditions"
        [
            testCaseAsync
                "People revisions bind profiles access no-ops retries and erased replay"
                (run peopleRevisions)
            testCaseAsync
                "erasure review covers notes work and complete reminder lifecycle without global-head coupling"
                (run familyReview)
        ]
