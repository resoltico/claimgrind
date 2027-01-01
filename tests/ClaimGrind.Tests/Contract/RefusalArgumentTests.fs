module ClaimGrind.Tests.RefusalArgumentTests

open System
open System.IO
open System.Text.Json
open Expecto
open Microsoft.FSharp.Reflection
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.TestSupport

let private at = DateTimeOffset(2026, 11, 9, 12, 0, 0, TimeSpan.Zero)

let private attachment =
    AttachmentId.create (Guid.Parse "019a0000-0000-7000-8000-000000000001")
    |> Option.get

// Each refusal names the one that follows it, without a wildcard. So a new kind of refusal does not
// compile until it has a sample here, and the count below fails if nothing leads to it.

let private afterCase =
    function
    | CaseRefusal.AssigneeUnavailable -> Some CaseRefusal.FamilyChanged
    | CaseRefusal.FamilyChanged -> Some(CaseRefusal.NotOffered CaseRequirement.Closed)
    | CaseRefusal.NotOffered _ -> Some CaseRefusal.CorrectionRequiresExistingValue
    | CaseRefusal.CorrectionRequiresExistingValue -> Some CaseRefusal.PaymentNotFound
    | CaseRefusal.PaymentNotFound -> Some CaseRefusal.PartyLimit
    | CaseRefusal.PartyLimit -> Some CaseRefusal.SelfLink
    | CaseRefusal.SelfLink -> Some CaseRefusal.DuplicateLink
    | CaseRefusal.DuplicateLink -> Some CaseRefusal.LinkLimitReached
    | CaseRefusal.LinkLimitReached -> None

let private afterPeople =
    function
    | PeopleRefusal.LastOwner -> Some PeopleRefusal.DistinctOwnerRequired
    | PeopleRefusal.DistinctOwnerRequired -> Some PeopleRefusal.ActorAlreadyRegistered
    | PeopleRefusal.ActorAlreadyRegistered -> Some PeopleRefusal.ActorUnknown
    | PeopleRefusal.ActorUnknown -> Some PeopleRefusal.ActorChanged
    | PeopleRefusal.ActorChanged ->
        Some(
            PeopleRefusal.HumanPrincipalRequired
                {
                    Role = Role.DataSteward
                    Scope = Scope.Installation
                }
        )
    | PeopleRefusal.HumanPrincipalRequired _ -> Some PeopleRefusal.RoleScopeNotApplicable
    | PeopleRefusal.RoleScopeNotApplicable -> Some PeopleRefusal.IdentityReserved
    | PeopleRefusal.IdentityReserved -> None

let private anyCapability = Vocabulary.all Capability.vocabulary |> List.head

let private afterAccess =
    function
    | AccessRefusal.ResourceUnavailable -> Some(AccessRefusal.NotAuthorized anyCapability)
    | AccessRefusal.NotAuthorized _ -> Some(AccessRefusal.HumanAccountRequired anyCapability)
    | AccessRefusal.HumanAccountRequired _ ->
        Some(AccessRefusal.RequesterNotActive RequesterKind.NoRoles)
    | AccessRefusal.RequesterNotActive _ -> None

let private first =
    Refusal.invalidInput (InputTarget.Reason, Violation.TextRequired)

let private following refusal =
    let within wrap next last =
        next |> Option.map wrap |> Option.defaultValue last |> Some

    match refusal with
    | Refusal.InvalidInput _ ->
        RevisionConflictInfo.at (CaseFixtures.revision 7L)
        |> RevisionConflictInfo.explain ConflictChanges.Withheld
        |> Refusal.RevisionConflict
        |> Some
    | Refusal.RevisionConflict _ -> Some(Refusal.Case CaseRefusal.AssigneeUnavailable)
    | Refusal.Case case ->
        within
            Refusal.Case
            (afterCase case)
            (Refusal.Reminder(ReminderRuleRefusal.NotOffered ReminderState.Completed))
    | Refusal.Reminder(ReminderRuleRefusal.NotOffered _) ->
        Some(Refusal.People PeopleRefusal.LastOwner)
    | Refusal.People people ->
        within
            Refusal.People
            (afterPeople people)
            (Refusal.Access AccessRefusal.ResourceUnavailable)
    | Refusal.Access access ->
        within
            Refusal.Access
            (afterAccess access)
            (Refusal.OperationIdOutOfWindow(at, at.AddDays 1.))
    | Refusal.OperationIdOutOfWindow _ ->
        Some(Refusal.OperationClockUnavailable(at, at.AddDays -1.))
    | Refusal.OperationClockUnavailable _ -> Some Refusal.IdempotencyConflict
    | Refusal.IdempotencyConflict -> Some(Refusal.AttachmentDuplicate attachment)
    | Refusal.AttachmentDuplicate _ -> Some Refusal.AttachmentCapacityReached
    | Refusal.AttachmentCapacityReached -> Some Refusal.AttachmentPreviewUnavailable
    | Refusal.AttachmentPreviewUnavailable -> Some Refusal.NoChanges
    | Refusal.NoChanges -> Some Refusal.InvalidCursor
    | Refusal.InvalidCursor -> Some Refusal.TraversalChanged
    | Refusal.TraversalChanged -> Some(Refusal.CaseDateRange CaseDateFilter.RegisteredThrough)
    | Refusal.CaseDateRange _ -> Some Refusal.DisclosureDateRange
    | Refusal.DisclosureDateRange -> Some Refusal.RegisterMaintenance
    | Refusal.RegisterMaintenance -> Some Refusal.ApprovalRequired
    | Refusal.ApprovalRequired -> None

let private kinds =
    Some first
    |> List.unfold (Option.map (fun refusal -> refusal, following refusal))

/// These choose their sentence by the value they carry.
let private sentencesByValue =
    [
        for capability in Vocabulary.all Capability.vocabulary do
            Refusal.Access(AccessRefusal.NotAuthorized capability)
        for state in Vocabulary.all RequesterKind.vocabulary do
            Refusal.Access(AccessRefusal.RequesterNotActive state)
    ]

let private violationsWithValues =
    [
        Violation.TooLong 200
        Violation.DecimalFormat(12, 2)
        Violation.MoneyFractionDigits 2
        Violation.MoneyWholeNumbers "JPY"
        Violation.PageLimitRange 50
        Violation.GrantCountRange 48
    ]

let private violationCases = FSharpType.GetUnionCases typeof<Violation>

let private violations =
    [
        for case in violationCases do
            if Array.isEmpty (case.GetFields()) then
                FSharpValue.MakeUnion(case, [||]) |> nonNull |> unbox<Violation>
    ]
    @ violationsWithValues

let private templates =
    lazy
        (let path =
            Path.Combine(
                RepositoryRoot.find (),
                "src/ClaimGrind.Presentation/Messages/Localization/en.json"
            )

         use document = JsonDocument.Parse(File.ReadAllBytes path)

         document.RootElement.EnumerateObject()
         |> Seq.map (fun entry ->
             entry.Name,
             entry.Value.GetProperty("text").GetString()
             |> nonNull
             |> Template.parse
             |> Result.defaultWith failtest)
         |> Map.ofSeq)

let private declared (message: PresentedMessage) =
    Expect.equal
        (message.Arguments |> Map.keys |> Set.ofSeq)
        (Template.arguments templates.Value[message.MessageId])
        (message.MessageId + " is sent with the arguments its sentence names")

let private presented refusal =
    match HumanReplies.rejection refusal with
    | HumanRejection.Refused advice
    | HumanRejection.Conflict(advice, _, _) -> declared advice.Message
    | HumanRejection.Input(advice, issues) ->
        declared advice.Message

        for issue in issues do
            declared issue.Message

[<Tests>]
let tests =
    testList
        "refusal arguments"
        [
            testCase "every kind of refusal has a sample" (fun () ->
                Expect.equal
                    (kinds |> List.map DiagnosticCodecs.code |> List.sort)
                    (List.sort DiagnosticCodecs.codes)
                    "The samples cover each declared diagnostic once")
            testCase "every violation has a sample" (fun () ->
                Expect.equal
                    (violations |> List.distinct |> List.length)
                    violationCases.Length
                    "A violation that carries a value needs one in violationsWithValues")
            testCase "every refusal is sent with the arguments its sentence names" (fun () ->
                kinds @ sentencesByValue |> List.iter presented)
            testCase "every input issue is sent with the arguments its sentence names" (fun () ->
                for violation in violations do
                    presented (Refusal.invalidInput (InputTarget.Reason, violation)))
        ]
