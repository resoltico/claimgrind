module ClaimGrind.IntegrationTests.RepeatedReviewTests

open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Tasks
open ClaimGrind.Application
open ClaimGrind.Application.Contracts
open ClaimGrind.Json
open ClaimGrind.Presentation
open ClaimGrind.Server
open ClaimGrind.TestSupport
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.Wire

let private token = System.Threading.CancellationToken.None

/// The paths at which two replies differ, without the positions of list items.
let rec private differences path left right =
    match left, right with
    | JsonValue.Object left, JsonValue.Object right when List.map fst left = List.map fst right ->
        List.zip left right
        |> List.collect (fun ((name, left), (_, right)) -> differences (path @ [ name ]) left right)
    | JsonValue.Array left, JsonValue.Array right when left.Length = right.Length ->
        List.zip left right
        |> List.collect (fun (left, right) -> differences path left right)
    | _ when left = right -> []
    | _ -> [ String.concat "." path ]

let private text target value =
    Submissions.text (Submissions.input target) value

/// The Web asks for an open review again and shows it only if nothing but this time changed.
let private everyReview () =
    task {
        let! database = PostgresFixture.create ()
        let fixture = database.Fixture

        use _owned =
            { new System.IDisposable with
                member _.Dispose() = fixture.Dispose()
            }

        let! owner = caseWorker fixture

        let! steward =
            grant
                owner
                (id fixture 5)
                fixture.Owner
                {
                    Role = Role.DataSteward
                    Scope = GrantTarget.Installation
                }
                true

        acceptedPeople steward

        let! peer =
            ApprovedService.executeSubmission
                owner
                (request fixture 6 "REVIEW-PEER" 0L "case.open" Map.empty)
                token

        accepted peer |> ignore
        let preview = ApiRoutes.route (ActorEndpoint.Operation OperationEndpoint.Preview)
        let mutable reviewed = Set.empty
        let mutable unapprovedRefused = Set.empty

        /// Reviews a task twice, compares the replies, then carries it out for the next step.
        let step (submission: OperationSubmission) =
            task {
                let name = TaskId.token submission.Task

                let prepared =
                    Api.operationPreview.Input.Write submission
                    |> preview.Prepare
                    |> Result.defaultWith (fun error -> failtestf "%s: %A" name error)

                let ask () =
                    task {
                        let! reply =
                            prepared.Invoke
                                Representation.Human
                                (ClaimGrind.Server.RouteRequester.Proven owner)
                                token
                                ignore

                        return reply.Wire
                    }

                let! first = ask ()
                let! second = ask ()

                Expect.equal
                    (first
                     |> JsonValue.tryMember "outcome"
                     |> Option.bind (JsonValue.tryMember "kind"))
                    (Some(JsonValue.String "REVIEWED"))
                    $"{name} is reviewed: %A{first}"

                Expect.equal
                    (differences [] first second)
                    [ "outcome.review.document.basis.observation.observedAt" ]
                    $"{name} differs only in the time at which it was read"

                // A stolen session can send everything but the approval.
                if (Registry.findDeclaration submission.Task |> Option.get).RequiresApproval then
                    let! unapproved = Service.executeSubmission owner submission token

                    Expect.equal
                        unapproved.Outcome
                        (ExecuteResult.Rejected Refusal.ApprovalRequired)
                        $"{name} needs an approval"

                    unapprovedRefused <- Set.add name unapprovedRefused

                let! reply =
                    if name = "attachment.add" then
                        Service.executeAttachmentUpload
                            owner
                            submission
                            (System.ReadOnlyMemory(Encoding.UTF8.GetBytes "abc"))
                            token
                    else
                        ApprovedService.executeSubmission owner submission token

                match reply.Outcome with
                | ExecuteResult.Accepted _ -> ()
                | other -> failtestf "%s is carried out: %A" name other

                reviewed <- Set.add name reviewed
            }

        let registration = Submissions.fields (RegistrationInput.values registration)
        do! step (request fixture 10 "REVIEW" 0L "case.open" registration)
        let target = caseTarget fixture "REVIEW"

        let revision () =
            task {
                let! reply = Service.get owner { Target = target } token

                match reply with
                | Outcome.Succeeded current -> return Revision.value current.Snapshot.Revision
                | other -> return failtestf "The case is read: %A" other
            }

        let onCase number name inputs =
            task {
                let! revision = revision ()
                do! step (request fixture number "REVIEW" revision name inputs)
            }

        let onPart number name binding inputs =
            step (Submissions.createRaw name (id fixture number) binding (Map.ofList inputs))

        let link selected = OperationBinding.Link(target, selected)
        let note selected = OperationBinding.Note(target, selected)

        let party selected =
            OperationBinding.Party(target, selected)

        let reminder selected =
            OperationBinding.Reminder(target, selected)

        let attachment selected =
            OperationBinding.Attachment(target, selected)

        let reason = Map.ofList [ text InputTarget.Reason "Synthetic reason" ]

        do!
            onPart
                20
                "link.add"
                (link None)
                [
                    Submissions.input InputTarget.LinkTarget,
                    SubmissionValue.RelatedCase(caseTarget fixture "REVIEW-PEER")
                    text InputTarget.LinkNote "Same accident"
                ]

        do! onPart 21 "link.remove" (link (Some(id fixture 20))) []
        do! onPart 22 "note.add" (note None) [ text InputTarget.NoteText "Synthetic note" ]
        do! onPart 23 "note.remove" (note (Some(id fixture 22))) []

        do!
            onPart
                24
                "party.add"
                (party None)
                [
                    text InputTarget.PartyRole "CLAIMANT"
                    text InputTarget.PartyName "Synthetic Claimant"
                ]

        let! reply = Service.get owner { Target = target } token

        let claimant =
            match reply with
            | Outcome.Succeeded current ->
                current.Parties
                |> List.pick (fun party ->
                    if
                        party.Content.Name
                        |> Option.exists (PartyName.format >> (=) "Synthetic Claimant")
                    then
                        Some(PartyId.value party.PartyId)
                    else
                        None)
            | other -> failtestf "The case is read: %A" other

        do!
            onPart
                25
                "party.update"
                (party (Some(claimant, 1L)))
                [ text InputTarget.PartyDetails "Second floor" ]

        do! onPart 26 "party.remove" (party (Some(claimant, 2L))) []

        let plan = Submissions.reminderPlan "Follow up" "2026-01-01"
        let due = [ text InputTarget.ReminderDueDate "2026-01-02" ]

        let planned number revision =
            reminder (Some(id fixture number, revision))

        do! onPart 30 "reminder.create" (reminder None) (Map.toList plan)

        do!
            onPart
                31
                "reminder.update"
                (planned 30 1L)
                (Submissions.reminderPlan "Updated" "2026-01-01" |> Map.toList)

        do! onPart 32 "reminder.complete" (planned 30 2L) []
        do! onPart 33 "reminder.reopen" (planned 30 3L) due
        do! onPart 34 "reminder.cancel" (planned 30 4L) []
        do! onPart 35 "reminder.reopen" (planned 30 5L) due
        do! onPart 36 "reminder.completeAndPlanNext" (planned 30 6L) (Map.toList plan)

        do!
            onPart
                37
                "work.update"
                (OperationBinding.Work(target, 0L))
                (Submissions.work
                    {
                        Responsible = WorkValue.Keep
                        Summary = WorkValue.Set "Synthetic summary"
                    }
                 |> Map.toList)

        do!
            onPart
                40
                "attachment.add"
                (attachment None)
                [
                    text InputTarget.AttachmentName "synthetic.txt"
                    text InputTarget.AttachmentLength "3"
                    text
                        InputTarget.AttachmentDigest
                        "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
                ]

        do! onPart 41 "attachment.withdraw" (attachment (Some(id fixture 40))) []

        let policy value =
            Map.ofList [ Submissions.text (Submissions.field BusinessField.PolicyNumber) value ]

        let paid amount =
            DomainInputs.payment
            |> DomainInputs.paymentWith [ BusinessField.PaidAmount, amount ]
            |> PaymentInput.values
            |> Submissions.fields

        let payable amount =
            Map.ofList
                [
                    Submissions.text (Submissions.field BusinessField.PayableAmount) amount
                    Submissions.text (Submissions.field BusinessField.PayableCurrency) "EUR"
                ]

        do! onCase 50 "case.amendRegistration" (policy "REVIEW-AMENDED")

        do!
            onCase
                51
                "case.decide"
                (Submissions.fields (DecisionInput.values DomainInputs.decision))

        do! onCase 52 "case.reviseDecision" (payable "760.00")
        do! onCase 53 "case.recordPayment" (paid "100")

        // A correction becomes the entry that a later change names.
        let entry number =
            Map.ofList [ text InputTarget.PaymentId (string (id fixture number)) ]

        do! onCase 54 "case.correctPayment" (Map.foldBack Map.add (entry 53) (paid "90"))
        do! onCase 55 "case.removePayment" (entry 54)
        do! onCase 56 "case.correct" (policy "REVIEW-CORRECTED")
        do! onCase 57 "case.withdrawDecision" Map.empty
        do! onCase 58 "case.close" CaseTransitionInputs.closed
        do! onCase 59 "case.reopen" CaseTransitionInputs.reopened
        do! onCase 60 "case.void" reason
        do! onCase 61 "case.reinstate" reason
        do! onCase 62 "case.erase" Map.empty

        let human subject =
            PrincipalKey.human "https://issuer.example/" subject
            |> Result.defaultWith (string >> failtest)

        let onPerson number principal name inputs =
            task {
                let! submission =
                    personSubmission fixture.Store (id fixture number) principal None name inputs

                do! step submission
            }

        let profile = Submissions.profile DomainInputs.actorProfile

        let reader =
            {
                Role = Role.CaseReader
                Scope = GrantTarget.Installation
            }

        let first, second, admitted = human "first", human "second", human "admitted"
        do! onPerson 70 first "people.register" profile

        do!
            onPerson
                71
                admitted
                "people.admit"
                (Map.add
                    (Submissions.input InputTarget.Grants)
                    (SubmissionValue.Rows [ Submissions.grant reader ])
                    profile)

        do! onPerson 72 first "people.grant" (Submissions.grant reader)
        do! onPerson 73 first "people.revoke" (Submissions.grant reader)

        do!
            onPerson
                74
                first
                "people.setProfile"
                (Submissions.profile
                    { DomainInputs.actorProfile with
                        DisplayName = "Another synthetic name"
                    })

        do! onPerson 75 first "people.disable" Map.empty
        do! onPerson 76 first "people.enable" Map.empty

        do!
            onPerson
                77
                first
                "people.changeSignInIdentity"
                (Submissions.principal second
                 |> Map.remove (Submissions.input InputTarget.PrincipalKind))

        do! onPerson 78 second "people.eraseProfile" Map.empty

        Expect.equal
            reviewed
            (Registry.clientDeclarations |> List.map (_.Id >> TaskId.token) |> Set.ofList)
            "Every task that a client can review has a step above"

        Expect.equal unapprovedRefused.Count 10 "Each command that needs an approval was refused"
    }

[<Tests>]
let tests =
    testCaseAsync
        "a review of any task asked for twice differs only in its time, and what needs an approval is refused without one"
        (async { do! everyReview () |> Async.AwaitTask })
