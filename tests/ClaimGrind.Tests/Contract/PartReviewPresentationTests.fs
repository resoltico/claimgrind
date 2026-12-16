module ClaimGrind.Tests.PartReviewPresentationTests

open System
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Domain.Changes
open ClaimGrind.Presentation
open ClaimGrind.TestSupport

let private id = Guid.Parse "10000000-0000-7000-8000-000000000001"

let private references =
    {
        ChangeReferences.Actors = []
        Cases = []
    }

let private fields =
    ResponseExamples.snapshot.State |> CaseState.fields |> Option.get

let private caseValue status finance =
    {
        CaseValue.Reference = None
        Lifecycle = Lifecycle.Active
        Handling =
            if status = CaseStatus.Opened then
                Handling.Open
            else
                Handling.Closed
                    {
                        Outcome = ClosureOutcome.Settled
                        Note = None
                    }
        Content =
            Some
                {
                    Registration = fields.Registration
                    Finance = finance
                }
        Disposition = None
        ReopenReason = None
    }

[<Tests>]
let closeReviewAttention =
    testCase "payments needing review appear in the close review notice region" (fun () ->
        let snapshot = ResponseExamples.snapshot
        let task = TaskId.ofLiteral "case.close"
        let binding = Binding.Case(CaseSelector.Id snapshot.CaseId, snapshot.Revision)

        let context =
            {
                RuntimeContext.ProductVersion = "synthetic"
                Basis = DomainInputs.workBasis
            }

        let review = Reviews.caseReview task binding (Some snapshot) snapshot context

        let submission =
            Submissions.create
                "case.close"
                id
                binding
                (Submissions.fields [ BusinessField.Outcome, "SETTLED" ])

        let notices facts =
            HumanReviewDocument.ofSubmission submission { review with ReviewFacts = facts }
            |> _.Document.Screen.Regions
            |> List.collect (fun region ->
                match region.Content with
                | RegionContent.Notice notices -> List.map _.MessageId notices
                | _ -> [])

        let key = "attention.PAYMENTS_NEED_REVIEW.label"

        Expect.contains
            (notices [ ReviewFact.PaymentsNeedReview ])
            key
            "Core fact renders as a notice"

        Expect.isFalse (notices [] |> List.contains key) "No warning without the core fact")

[<Tests>]
let receivedDateNotice =
    testCase "date ordering stays a non-blocking review notice and a coded DATA fact" (fun () ->
        let snapshot = ResponseExamples.snapshot
        let task = TaskId.ofLiteral "case.amendRegistration"
        let binding = Binding.Case(CaseSelector.Id snapshot.CaseId, snapshot.Revision)

        let context =
            {
                RuntimeContext.ProductVersion = "synthetic"
                Basis = DomainInputs.workBasis
            }

        let review = Reviews.caseReview task binding (Some snapshot) snapshot context

        let review =
            { review with
                ReviewFacts = [ ReviewFact.ReceivedBeforeIncident ]
            }

        let submission =
            Submissions.create
                "case.amendRegistration"
                id
                binding
                (Submissions.fields [ BusinessField.ReceivedDate, "2026-04-04" ])

        let document = (HumanReviewDocument.ofSubmission submission review).Document

        let messages =
            document.Screen.Regions
            |> List.collect (fun region ->
                match region.Content with
                | RegionContent.Notice notices -> List.map _.MessageId notices
                | _ -> [])

        Expect.contains messages "notice.receivedBeforeIncident" "HUMAN review carries the notice"

        match document.Subject with
        | DocumentSubject.Review(ConfirmationTarget.Acknowledgement, _, _) -> ()
        | _ -> failtest "The date notice leaves confirmation unchanged."

        let data =
            ClaimGrind.Json.Codec.encode ClaimGrind.Wire.ReplyCodecs.review review
            |> System.Text.Encoding.UTF8.GetString

        Expect.stringContains
            data
            "\"reviewFacts\":[\"RECEIVED_BEFORE_INCIDENT\"]"
            "DATA review carries a code")

[<Tests>]
let reminderCreationReview =
    testCase "reminder creation omits a defaulted kind and includes an entered kind" (fun () ->
        let snapshot = ResponseExamples.snapshot
        let kind = TaskInputId.Target InputTarget.ReminderPlanKind

        let review =
            {
                Task = TaskId.ofLiteral "reminder.create"
                Opening = None
                Target = ReviewTarget.Case(snapshot.CaseId, snapshot.Reference)
                References = references
                Binding = Binding.ReminderNew(CaseSelector.Id snapshot.CaseId)
                Context =
                    {
                        ProductVersion = "synthetic"
                        Basis = DomainInputs.workBasis
                    }
                ChangesOwnSignInIdentity = false
                PaymentPayees = []
                ReviewFacts = []
                PaymentCurrencyMismatch = None
                AttachmentNameChange = None
                PeopleAccess = None
                Changes =
                    [
                        {
                            PartId = id
                            Revision = Revision.first
                            Description =
                                PartDescription.Reminder
                                    {
                                        Plans = { Before = None; After = None }
                                        Action = None
                                        Due = None
                                        Kind =
                                            Some
                                                {
                                                    Before = None
                                                    After = Some ReminderKind.FollowUp
                                                }
                                        DoneOn = None
                                        State =
                                            Some
                                                {
                                                    Before = None
                                                    After = Some ReminderState.Pending
                                                }
                                    }
                        }
                    ]
            }

        let omitted = ReviewScreen.operationReview Map.empty review

        let entered =
            ReviewScreen.operationReview (Map.ofList [ kind, InputValue.Text "FOLLOW_UP" ]) review

        Expect.isEmpty omitted.Changes "The default kind and initial state are not authored"

        Expect.equal
            (entered.Changes |> List.map _.LabelId)
            [ "field.kind.label" ]
            "An explicitly selected default is still authored")

[<Tests>]
let noteCreationReview =
    testCase "creating a note reviews only the authored note text" (fun () ->
        let snapshot = ResponseExamples.snapshot

        let note =
            NoteText.parse "Synthetic handling note"
            |> Result.defaultWith (string >> failtest)

        let review =
            {
                Task = TaskId.ofLiteral "note.add"
                Opening = None
                Target = ReviewTarget.Case(snapshot.CaseId, snapshot.Reference)
                References = references
                Binding = Binding.NoteNew(CaseSelector.Id snapshot.CaseId)
                Context =
                    {
                        ProductVersion = "synthetic"
                        Basis = DomainInputs.workBasis
                    }
                ChangesOwnSignInIdentity = false
                PaymentPayees = []
                ReviewFacts = []
                PaymentCurrencyMismatch = None
                AttachmentNameChange = None
                PeopleAccess = None
                Changes =
                    [
                        {
                            PartId = id
                            Revision = Revision.first
                            Description =
                                PartDescription.Note
                                    {
                                        Text = Some { Before = None; After = Some note }
                                        Removed = Some { Before = None; After = Some false }
                                    }
                        }
                    ]
            }

        let result = ReviewScreen.operationReview Map.empty review

        Expect.equal
            (result.Changes |> List.map _.LabelId)
            [ "field.noteText.label" ]
            "The initial removal marker is a creation default"

    )

[<Tests>]
let tests =
    testList
        "shared part review facts"
        [
            testCase
                "the shared case-part review adapter retains the accepted stewardship reason"
                (fun () ->
                    let before = caseValue CaseStatus.Opened fields.Finance

                    let reason =
                        Reason.parse "Exact 1.0000 العربية" |> Result.toOption |> Option.get

                    let after =
                        { before with
                            Lifecycle = Lifecycle.Voided
                            Disposition = Some(CaseDisposition.Voided reason)
                        }

                    let description =
                        CaseDescription.describe
                            (CaseFixtures.reference "CC-ZQ16-FT6R-54T8-E39K-67")
                            (Some before)
                            after

                    let changes, _ =
                        ReviewScreen.describePart references id (PartDescription.Case description)

                    let reasonChange =
                        changes |> List.find (fun change -> change.LabelId = "field.reason.label")

                    Expect.equal
                        reasonChange.After
                        (PresentedValue.Narrative "Exact 1.0000 العربية")
                        "Exact authored reason")
            testCase
                "unchanged case money retains its unit and is not split into scalar currency fields"
                (fun () ->
                    let before = caseValue CaseStatus.Opened fields.Finance
                    let after = caseValue CaseStatus.Closed fields.Finance

                    let description =
                        CaseDescription.describe
                            (CaseFixtures.reference "CC-ZQ16-FT6R-54T8-E39K-67")
                            (Some before)
                            after

                    let _, unchanged =
                        ReviewScreen.describePart references id (PartDescription.Case description)

                    let claimed = unchanged |> List.find (fun entry -> entry.Key = "claimedAmount")

                    match claimed.Value with
                    | PresentedValue.Money money ->
                        Expect.equal (Money.format money.Value) "1000" "Unchanged amount"
                        Expect.equal (Money.currency money.Value) "EUR" "Unchanged monetary unit"
                    | other -> failtestf "Expected atomic money, got %A" other

                    Expect.isFalse
                        (unchanged |> List.exists (fun entry -> entry.Key = "claimedCurrency"))
                        "Currency is part of the money value")
            testCase
                "a currency-only correction changes money rather than labeling its currency unchanged"
                (fun () ->
                    let decision = DomainInputs.admittedDecision DomainInputs.decision

                    let finance = FinancialPosition.withDecision (Some decision) fields.Finance

                    let changedDecision =
                        Decision.replace
                            [
                                BusinessField.PayableCurrency,
                                Admitted.Currency(
                                    Currency.parse "USD" |> Result.toOption |> Option.get
                                )
                            ]
                            decision
                        |> Result.toOption
                        |> Option.get

                    let changedFinance =
                        FinancialPosition.withDecision (Some changedDecision) finance

                    let description =
                        CaseDescription.describe
                            (CaseFixtures.reference "CC-ZQ16-FT6R-54T8-E39K-67")
                            (Some(caseValue CaseStatus.Opened finance))
                            (caseValue CaseStatus.Opened changedFinance)

                    let changes, unchanged =
                        ReviewScreen.describePart references id (PartDescription.Case description)

                    let money =
                        changes
                        |> List.find (fun change ->
                            change.Key.EndsWith(".payableAmount", StringComparison.Ordinal))

                    match money.Before, money.After with
                    | PresentedValue.Money before, PresentedValue.Money after ->
                        Expect.equal
                            (Money.currency before.Value, Money.currency after.Value)
                            ("EUR", "USD")
                            "Both authoritative units are visible"
                    | other -> failtestf "Expected a monetary difference: %A" other

                    Expect.isFalse
                        (unchanged
                         |> List.exists (fun entry ->
                             List.contains entry.Key [ "payableAmount"; "payableCurrency" ]))
                        "Changed money is not declared unchanged")
            testCase
                "person descriptions retain kind, issuer and subject as separate labeled facts"
                (fun () ->
                    let principal =
                        PrincipalKey.human "https://issuer.example/" "subject-1"
                        |> Result.toOption
                        |> Option.get

                    let value =
                        {
                            PersonValue.Principal = Some principal
                            Enabled = true
                            Profile = ProfileValue.Absent
                            Grants = []
                        }

                    let description = PersonDescription.describe None value

                    let changes, _ =
                        ReviewScreen.describePart
                            references
                            id
                            (PartDescription.Person description)

                    let value label =
                        changes |> List.find (fun change -> change.LabelId = label) |> _.After

                    Expect.equal
                        (value "field.principal.kind.label")
                        (PresentedValue.Code("principalKind", "HUMAN"))
                        "Account kind"

                    Expect.equal
                        (value "field.principal.issuer.label")
                        (PresentedValue.Identifier "https://issuer.example/")
                        "Issuer"

                    Expect.equal
                        (value "field.principal.subject.label")
                        (PresentedValue.Identifier "subject-1")
                        "Subject")
            testCase
                "unchanged profiles and installation scopes remain visible and localizable"
                (fun () ->
                    let person = ClaimGrind.Tests.TaskBuilders.person ()

                    let value =
                        {
                            PersonValue.Principal = None
                            Enabled = false
                            Profile = person.Profile
                            Grants =
                                [
                                    {
                                        Grant =
                                            {
                                                Role = Role.CaseReader
                                                Scope = Scope.Installation
                                            }
                                        Active = true
                                    }
                                ]
                        }

                    let description = PersonDescription.describe (Some person) value

                    let changes, unchanged =
                        ReviewScreen.describePart
                            references
                            id
                            (PartDescription.Person description)

                    Expect.contains
                        (unchanged |> List.map _.LabelId)
                        "field.profile.displayName.label"
                        "Unchanged profile name"

                    let role =
                        changes
                        |> List.find (fun change -> change.LabelId = "role.CASE_READER.label")

                    Expect.equal
                        role.After
                        (PresentedValue.Code("scope", "INSTALLATION"))
                        "Scope uses the translated vocabulary, not raw identifier text")
        ]
