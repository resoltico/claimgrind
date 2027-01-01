module ClaimGrind.IntegrationTests.DiagnosticWitnesses

open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.TestSupport

open ClaimGrind.Json

open System
open System.Threading
open System.Text.Json
open System.Threading.Tasks
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Application
open ClaimGrind.Application.Storage
open ClaimGrind.Application.Reads
open ClaimGrind.Application.Execution
open ClaimGrind.Application.Verification
open ClaimGrind.TestSupport.StoreFixtures
open ClaimGrind.IntegrationTests.ApplicationFixtures


let internal ct = CancellationToken.None

let internal decision: DecisionInput =
    (ClaimGrind.TestSupport.DomainInputs.decisionFrom
        [
            BusinessField.PaymentDecisionDate, ("2026-08-15")
            BusinessField.PayableAmount, ("750.00")
            BusinessField.PayableCurrency, ("EUR")
        ])

let internal baseline =
    lazy
        (let path =
            System.IO.Path.Combine(
                ClaimGrind.TestSupport.RepositoryRoot.find (),
                "tests/fixtures/refusal-baseline.json"
            )

         use document = JsonDocument.Parse(System.IO.File.ReadAllBytes path)

         document.RootElement.GetProperty("observations").EnumerateArray()
         |> Seq.collect (fun row ->
             let code = row.GetProperty("code").GetString() |> nonNull
             let action = row.GetProperty("action").GetString() |> nonNull

             if code = "INVALID_INPUT" then
                 seq {
                     yield (code, None), action

                     for issue in row.GetProperty("issues").EnumerateArray() do
                         yield
                             (issue.GetProperty("code").GetString() |> nonNull,
                              Some(issue.GetProperty("field").GetString() |> nonNull)),
                             action
                 }
             else
                 Seq.singleton (
                     (code, row.GetProperty("target").GetString() |> Option.ofObj),
                     action
                 ))
         |> Map.ofSeq)

let internal baselinePolicy code target action =
    match Map.tryFind (code, target) baseline.Value with
    | Some expected ->
        Expect.equal
            (string action)
            expected
            (sprintf "Captured repair action for %s at %A." code target)
    | None ->
        failtestf "Request diagnostic is absent from the independent baseline: %s %A" code target

let private templates =
    lazy
        (let path =
            System.IO.Path.Combine(
                RepositoryRoot.find (),
                "src/ClaimGrind.Presentation/Messages/Localization/en.json"
            )

         use document = JsonDocument.Parse(System.IO.File.ReadAllBytes path)

         document.RootElement.EnumerateObject()
         |> Seq.map (fun entry ->
             entry.Name,
             entry.Value.GetProperty("text").GetString()
             |> nonNull
             |> Template.parse
             |> Result.defaultWith failtest)
         |> Map.ofSeq)

/// The CLI refuses to print a message with other arguments than its sentence names.
let private declaredArguments (message: PresentedMessage) =
    Expect.equal
        (message.Arguments |> Map.keys |> Set.ofSeq)
        (Template.arguments templates.Value[message.MessageId])
        (message.MessageId + " is sent with the arguments its sentence names")

let private presentedArguments reason =
    match HumanReplies.rejection reason with
    | HumanRejection.Refused advice -> declaredArguments advice.Message
    | HumanRejection.Input(advice, issues) ->
        declaredArguments advice.Message

        for issue in issues do
            declaredArguments issue.Message
    | HumanRejection.Conflict(advice, _, _) -> declaredArguments advice.Message

let internal diagnostic reason =
    presentedArguments reason
    let identifier = DiagnosticCodecs.code reason

    let reply = RepresentationReply.Data(Outcome<CaseReadModel>.Rejected reason)
    let encoded = Codec.encode Api.caseGet.Output reply

    let dataReason =
        match reason with
        | Refusal.RevisionConflict conflict ->
            Refusal.RevisionConflict(RevisionConflictInfo.offerCaseRead None conflict)
        | _ -> reason

    Expect.equal
        (Codec.decode Limits.MaximumResponseBytes Api.caseGet.Output encoded)
        (Ok(RepresentationReply.Data(Outcome<CaseReadModel>.Rejected dataReason)))
        "Every DATA refusal round-trips its fields, independently of HUMAN navigation"

    use document = JsonDocument.Parse(encoded.AsMemory())

    let token =
        document.RootElement
            .GetProperty("outcome")
            .GetProperty("rejection")
            .GetProperty("code")
            .GetString()

    Expect.equal
        token
        (identifier)
        "The public diagnostic token agrees with the request-producing core refusal"

    match reason with
    | Refusal.InvalidInput issues ->
        baselinePolicy "INVALID_INPUT" None RecommendedAction.CorrectInput

        ("INVALID_INPUT", None)
        :: (InputIssues.toList issues
            |> List.map (fun issue ->
                let code, _ = DiagnosticCodecs.describeIssue issue
                let target = Some(InputTarget.token issue.Target)
                baselinePolicy code target RecommendedAction.CorrectInput
                code, target))
    | reason ->
        let target =
            match reason with
            | Refusal.InvalidCursor
            | Refusal.TraversalChanged -> Some(InputTarget.token InputTarget.Cursor)
            | Refusal.OperationIdOutOfWindow _ -> Some(InputTarget.token InputTarget.OperationId)
            | _ -> None

        baselinePolicy identifier target reason.Action
        [ identifier, target ]

let internal refused (reply: ExecuteReply) =
    match reply.Outcome with
    | ExecuteResult.Rejected reason -> diagnostic reason
    | other -> failtestf "The request must produce a public refusal: %A" other

let internal queryRefused =
    function
    | Outcome.Rejected reason -> diagnostic reason
    | _ -> failtest "The query must produce a public refusal."

let internal execute actor pending =
    (ApprovedService.executeSubmission (actor: ServiceContext) ((pending)) (ct))

let internal opening fixture values =
    request
        fixture
        10
        "REACH-1"
        0L
        "case.open"
        (Submissions.fields (RegistrationInput.values values))

let internal textRequests fixture () =
    [
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, ("") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, (String(char 0xD800, 1)) ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, (" Synthetic") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, (String('x', 201)) ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, ("Synthetic\nParty") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.PolicyNumber, ("Synthetic​Party") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.InsurerClaimReference, ("") ]
                (registration))
    ]

let internal registrationRequests fixture () =
    // The future-date witnesses must stay future whenever this runs, so
    // derive them from the run date (the fixture zone is Etc/UTC).
    let futureDate offset =
        DateOnly.FromDateTime(DateTime.UtcNow).AddDays offset
        |> CalendarDate.ofDate
        |> CalendarDate.format

    [
        for field, value in
            [ BusinessField.ClaimedAmount, "1"; BusinessField.ClaimedCurrency, "EUR" ] do
            Submissions.createRaw
                "case.open"
                (id fixture 10)
                (OperationBinding.CaseNew 0L)
                (Submissions.fields [ field, value ])

        opening
            fixture
            (DomainInputs.registrationWith
                [ BusinessField.ClaimedAmount, "1.5"; BusinessField.ClaimedCurrency, "JPY" ]
                registration)
        opening
            fixture
            (DomainInputs.registrationWith
                [ BusinessField.ClaimedAmount, "1.001"; BusinessField.ClaimedCurrency, "EUR" ]
                registration)
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.IncidentDate, ("not-a-date") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.ReceivedDate, ("not-a-date") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [
                    BusinessField.IncidentDate, (futureDate 1)
                    BusinessField.ReceivedDate, (futureDate 2)
                ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.IncidentCountry, ("Latvia") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.ClaimedAmount, ("-1") ]
                (registration))
        opening
            fixture
            (ClaimGrind.TestSupport.DomainInputs.registrationWith
                [ BusinessField.ClaimedCurrency, ("Euro") ]
                (registration))
    ]

let internal controlRequests fixture () =
    [
        Submissions.createRaw
            "case.close"
            (id fixture 10)
            (OperationBinding.Case(CaseSelector.Reference "bad reference", 1L, None))
            CaseTransitionInputs.closed
        ClaimGrind.TestSupport.Submissions.withOperationId
            (Guid.Empty)
            (openRequest fixture 10 "REACH-1")
        Submissions.createRaw
            "case.open"
            (id fixture 10)
            (OperationBinding.CaseNew -1L)
            (Submissions.fields (RegistrationInput.values registration))
    ]

let internal progressRequests fixture () =
    [
        request
            (fixture)
            (10)
            ("REACH-1")
            (1L)
            "case.decide"
            (ClaimGrind.TestSupport.Submissions.fields (
                DecisionInput.values (
                    (ClaimGrind.TestSupport.DomainInputs.decisionWith
                        [ BusinessField.PaymentDecisionDate, ("bad") ]
                        (decision))
                )
            ))
        request
            (fixture)
            (10)
            ("REACH-1")
            (1L)
            "case.decide"
            (ClaimGrind.TestSupport.Submissions.fields (
                DecisionInput.values (
                    (ClaimGrind.TestSupport.DomainInputs.decisionWith
                        [ BusinessField.PayableAmount, ("bad") ]
                        (decision))
                )
            ))
        request
            (fixture)
            (10)
            ("REACH-1")
            (1L)
            "case.decide"
            (ClaimGrind.TestSupport.Submissions.fields (
                DecisionInput.values (
                    (ClaimGrind.TestSupport.DomainInputs.decisionWith
                        [ BusinessField.PayableCurrency, ("bad") ]
                        (decision))
                )
            ))
        request
            (fixture)
            (10)
            ("REACH-1")
            (1L)
            "case.recordPayment"
            (ClaimGrind.TestSupport.Submissions.fields (
                PaymentInput.values (
                    (ClaimGrind.TestSupport.DomainInputs.paymentFrom
                        [ BusinessField.PaymentDate, ("bad") ])
                )
            ))
        request
            (fixture)
            (10)
            ("REACH-1")
            (1L)
            "case.void"
            (Map.ofList
                [
                    TaskInputId.Target InputTarget.Reason,
                    ClaimGrind.Application.Contracts.SubmissionValue.Text("")
                ])
    ]

let internal scalarRequests fixture () =
    textRequests fixture ()
    @ registrationRequests fixture ()
    @ controlRequests fixture ()
    @ [
        request
            (fixture)
            (10)
            ("REACH-DESCRIPTION")
            (0L)
            "case.open"
            (ClaimGrind.TestSupport.Submissions.fields (
                RegistrationInput.values (
                    (DomainInputs.registrationWith
                        [ BusinessField.IncidentDescription, "" ]
                        registration)
                )
            ))
    ]

let internal workScalarRequests fixture () =
    let work operation revision responsible summary =
        (ClaimGrind.TestSupport.Submissions.createRaw)
            "work.update"
            (id fixture operation)
            (ClaimGrind.Application.Contracts.OperationBinding.Work(
                (caseTarget fixture "REACH-WORK"),
                (revision)
            ))
            (ClaimGrind.TestSupport.Submissions.work (
                {
                    Responsible = responsible
                    Summary = summary
                }
            ))

    let reminder operation taskName selected values =
        Submissions.createRaw
            taskName
            (id fixture operation)
            (OperationBinding.Reminder((caseTarget fixture "REACH-WORK"), selected))
            values

    [
        work 500 0L (WorkValue.Set "invalid") WorkValue.Keep
        work 501 0L WorkValue.Keep (WorkValue.Set "")
        work 502 0L WorkValue.Keep WorkValue.Keep
        work 503 -1L WorkValue.Keep (WorkValue.Set "A summary")
        reminder (504) "reminder.complete" (Some((Guid.Empty), (1L))) (Map.empty)
        reminder (505) "reminder.complete" (Some((id fixture 700), (-1L))) (Map.empty)
        reminder
            (506)
            "reminder.create"
            (None)
            (ClaimGrind.TestSupport.Submissions.reminderPlan ("") ("invalid"))
        reminder
            (507)
            "reminder.create"
            (None)
            (ClaimGrind.TestSupport.Submissions.reminderPlan (String('a', 201)) ("2027-01-01"))
        work 508 0L WorkValue.Keep (WorkValue.Set(String('a', 601)))
    ]
