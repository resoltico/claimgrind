namespace ClaimGrind.Presentation

open System.Text.Json
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

[<RequireQualifiedAccess>]
type HumanDisclosure =
    | Current
    | Partial
    | Full
    | Summary
    | Withheld
    | Erased
    | None

[<RequireQualifiedAccess>]
type ObservationBasis =
    | Snapshot of WorkDateBasis
    | Unavailable

[<RequireQualifiedAccess>]
type ConfirmationTarget =
    | Acknowledgement
    | CaseReference of CaseReference
    | Operation of System.Guid
    | Principal of confirmationText: string

module ConfirmationTarget =
    // A quoted JSON spelling contains at most six characters per UTF-16 code unit plus quotes.
    let maximumPrincipalTextCharacters = 6 * PrincipalKey.MaximumSignInIdCharacters + 2

    let principal (subject: string) =
        // A leading quote distinguishes the quoted form from every verbatim spelling.
        let needsQuoting =
            subject.StartsWith('"') || not (TextDisplay.warning subject).CodePoints.IsEmpty

        if needsQuoting then
            let quote = string '"'
            ConfirmationTarget.Principal(quote + JsonEncodedText.Encode(subject).ToString() + quote)
        else
            ConfirmationTarget.Principal subject

    let exactText =
        function
        | ConfirmationTarget.Acknowledgement -> None
        | ConfirmationTarget.CaseReference reference -> Some(CaseReference.format reference)
        | ConfirmationTarget.Operation id -> Some(id.ToString("D"))
        | ConfirmationTarget.Principal text -> Some text

    let text target = exactText target |> Option.get

type RequesterSubject =
    {
        State: RequesterKind
        AuthorityVersion: int64 option
        TerminationScope: SessionTerminationScope option
        InstallationId: System.Guid option
        ActorId: ActorId option
        ViewRefusals: (QueryTaskId * HumanAdvice) list option
        CaseOpenRefusal: HumanAdvice option
    }

[<RequireQualifiedAccess>]
type DocumentSubject =
    | Case of CaseId * revision: Revision * workRevision: Revision
    | Person of ActorId
    | Requester of RequesterSubject
    | List
    | Review of ConfirmationTarget * Consequence * CaseRef option
    | Receipt of OperationId
    | Operation of System.Guid

type AttachmentObservation = { CaseId: CaseId; Sequence: Sequence }

type HumanDocument =
    {
        Subject: DocumentSubject
        Screen: Screen
        Actions: Affordance list
        Links: NamedLink list
        NextCursor: string option
        Basis: ObservationBasis
        Disclosure: HumanDisclosure
        History: HistoryAccess option
        AttachmentObservation: AttachmentObservation option
    }

type HumanReview =
    {
        Document: HumanDocument
        Presentation: ReviewPresentation
    }

/// Required identity facts follow the reviewed binding's typed subject.
module ReviewIdentity =
    let child =
        function
        | Binding.CasePayment(_, id) ->
            Some("paymentId", "field.paymentId.label", OperationId.value id)
        | Binding.Reminder(_, id, _) ->
            Some("reminderId", "field.reminderId.label", ReminderId.value id)
        | Binding.Party(_, id, _) -> Some("partyId", "field.partyId.label", PartyId.value id)
        | Binding.Note(_, id) -> Some("noteId", "field.noteId.label", NoteId.value id)
        | Binding.Attachment(_, id) ->
            Some("attachmentId", "field.attachmentId.label", AttachmentId.value id)
        | Binding.Link(_, id) -> Some("linkId", "field.linkId.label", LinkId.value id)
        | _ -> None

    let caseLink reference =
        NamedLink.create
            "field.caseReference.label"
            LinkRelation.OpenCase
            (Link.CaseGet
                {
                    Target = CaseSelector.Reference(CaseReference.format reference)
                })

    let linkedCaseReference document =
        match document.Links with
        | [ {
                Relation = LinkRelation.OpenCase
                Link = Link.CaseGet { Target = CaseSelector.Reference raw }
            } ] -> CaseReference.parse raw |> Result.toOption
        | _ -> None

    let entries document =
        match
            document.Screen.Regions
            |> List.filter (fun region -> region.Role = RegionRole.Identity)
        with
        | [ {
                Content = RegionContent.Entries entries
            } ] -> entries
        | _ -> []

    let value key (entries: Entry list) =
        match List.filter (fun (entry: Entry) -> entry.Key = key) entries with
        | [ entry ] -> Some entry.Value
        | _ -> None

    let childValue document key =
        document.Screen.Regions
        |> List.collect (fun region ->
            match region.Role, region.Content with
            | RegionRole.Details, RegionContent.Entries entries -> entries
            | _ -> [])
        |> value key

    let referenceMatches expected actual =
        CaseReference.parse expected
        |> Result.toOption
        |> Option.exists (fun reference ->
            CaseReference.identity reference = CaseReference.identity actual)

    let principal entries =
        match value "principalKind" entries, value "issuer" entries, value "subject" entries with
        | Some(PresentedValue.Code("principalKind", kind)),
          Some(PresentedValue.Identifier issuer),
          Some(PresentedValue.Identifier subject) ->
            PrincipalKind.vocabulary
            |> fun vocabulary -> Vocabulary.tryParse vocabulary kind
            |> Option.bind (fun kind -> PrincipalKey.ofKind kind issuer subject |> Result.toOption)
        | _ -> None

module HumanReview =
    let hasReviewedSubject review =
        match review.Document.Subject, review.Document.Basis, review.Document.Disclosure with
        | DocumentSubject.Review(ConfirmationTarget.Acknowledgement, consequence, _),
          ObservationBasis.Snapshot _,
          HumanDisclosure.Current -> consequence <> Consequence.Irreversible
        | DocumentSubject.Review(ConfirmationTarget.Principal text, _, _),
          ObservationBasis.Snapshot _,
          HumanDisclosure.Current -> (TextDisplay.warning text).CodePoints.IsEmpty
        | DocumentSubject.Review(_, Consequence.Irreversible, _),
          ObservationBasis.Snapshot _,
          HumanDisclosure.Current -> true
        | _ -> false

    let private reviewedAction review =
        match review.Document.Actions with
        | [ action ] -> action.Binding |> Option.map (fun binding -> action.Task, binding)
        | _ -> None

    let hasRequiredContext review =
        let document = review.Document
        let entries = ReviewIdentity.entries document
        let value key = ReviewIdentity.value key entries

        let exact expected =
            match document.Subject with
            | DocumentSubject.Review(confirmation, _, _) -> confirmation = expected
            | _ -> false

        let hasConsequence =
            document.Screen.Regions
            |> List.exists (fun region ->
                match region.Role, region.Content with
                | RegionRole.Notice, RegionContent.Notice(_ :: _) -> true
                | _ -> false)

        let validCase target =
            match document.Subject with
            | DocumentSubject.Review(confirmation, _, Some reviewed) ->
                let selected =
                    match target with
                    | CaseSelector.Id id -> id = reviewed.CaseId
                    | CaseSelector.Reference raw ->
                        ReviewIdentity.referenceMatches raw reviewed.CaseReference

                selected
                && ReviewIdentity.linkedCaseReference document = Some reviewed.CaseReference
                && value "reference" = Some(PresentedValue.Reference reviewed.CaseReference)
                && (match confirmation with
                    | ConfirmationTarget.CaseReference reference ->
                        reference = reviewed.CaseReference
                    | _ -> true)
            | _ -> false

        let withoutCase =
            match document.Subject with
            | DocumentSubject.Review(_, _, None) -> true
            | _ -> false

        match reviewedAction review with
        | Some(_, Binding.CaseNew _) ->
            withoutCase
            && value "reference" = Some(PresentedValue.Message "label.caseReferencePending")
        | Some(task, Binding.PeopleNew _) ->
            withoutCase
            && hasConsequence
            && (ReviewIdentity.principal entries
                |> Option.exists (fun principal ->
                    not (OperationSubmission.requiresPrincipalConfirmation task)
                    || (PrincipalKey.toInput principal).Subject
                       |> ConfirmationTarget.principal
                       |> exact))
        | Some(_, Binding.People(id, _)) ->
            withoutCase
            && hasConsequence
            && (match value "target" with
                | Some(PresentedValue.Actor actor) -> actor.ActorId = id
                | _ -> false)
        | Some(_, binding) ->
            hasConsequence
            && (Binding.caseTarget binding |> Option.exists validCase)
            && (ReviewIdentity.child binding
                |> Option.forall (fun (key, _, id) ->
                    ReviewIdentity.childValue document key =
                        Some(PresentedValue.Identifier(id.ToString("D")))))
        | None -> false

    /// An authorized case read can independently corroborate the pair supplied by preview.
    let observedCase document : CaseRef option =
        match document.Subject with
        | DocumentSubject.Case(id, _, _) when document.Disclosure = HumanDisclosure.Current ->
            match
                ReviewIdentity.entries document
                |> List.choose (fun entry ->
                    match entry.Value with
                    | PresentedValue.Reference reference -> Some reference
                    | _ -> None)
            with
            | [ reference ] ->
                Some
                    {
                        CaseId = id
                        CaseReference = reference
                    }
            | _ -> None
        | _ -> None

    let corroboratesCase observation review =
        match observation, review.Document.Subject with
        | None, _ -> true
        | Some expected, DocumentSubject.Review(_, _, Some actual) -> expected = actual
        | _ -> false

    let matchesSubmission (submission: OperationSubmission) review =
        let matchesTarget (reviewed: CaseRef) selector =
            match selector with
            | CaseSelector.Id id -> id = reviewed.CaseId
            | CaseSelector.Reference raw ->
                ReviewIdentity.referenceMatches raw reviewed.CaseReference

        let nonTarget binding =
            let replacement = CaseSelector.Reference ""

            match OperationSubmission.rawBinding binding with
            | OperationBinding.Payment(_, payment) -> OperationBinding.Payment(replacement, payment)
            | OperationBinding.Case(_, rev, token) -> OperationBinding.Case(replacement, rev, token)
            | OperationBinding.Work(_, rev) -> OperationBinding.Work(replacement, rev)
            | OperationBinding.Reminder(_, selected) ->
                OperationBinding.Reminder(replacement, selected)
            | OperationBinding.Party(_, selected) -> OperationBinding.Party(replacement, selected)
            | OperationBinding.Note(_, selected) -> OperationBinding.Note(replacement, selected)
            | OperationBinding.Attachment(_, selected) ->
                OperationBinding.Attachment(replacement, selected)
            | OperationBinding.Link(_, selected) -> OperationBinding.Link(replacement, selected)
            | other -> other

        match submission.Operation, reviewedAction review, review.Document.Subject with
        | Ok input,
          Some(task, binding),
          DocumentSubject.Review(confirmation, consequence, reviewedCase) ->
            task = submission.Task
            && consequence = TaskConsequences.ofTask task
            && (match
                    reviewedCase, Binding.caseTarget input.Binding, Binding.caseTarget binding
                with
                | Some reviewed, Some authored, Some action ->
                    matchesTarget reviewed authored && matchesTarget reviewed action
                | None, None, None -> true
                | _ -> false)
            && nonTarget input.Binding = nonTarget binding
            && (match binding with
                | Binding.PeopleNew _ ->
                    let reviewed = ReviewIdentity.principal (ReviewIdentity.entries review.Document)
                    reviewed = OperationSubmission.principalIdentity submission
                | _ -> true)
            && (let required =
                    match OperationSubmission.principalConfirmation submission with
                    | Some principal ->
                        ConfirmationTarget.principal (PrincipalKey.toInput principal).Subject
                    | None when consequence <> Consequence.Irreversible ->
                        ConfirmationTarget.Acknowledgement
                    | None ->
                        reviewedCase
                        |> Option.map (_.CaseReference >> ConfirmationTarget.CaseReference)
                        |> Option.defaultValue (ConfirmationTarget.Operation submission.OperationId)

                confirmation = required)
        | _ -> false


type HumanInputIssue =
    {
        Input: TaskInputId
        Row: TaskRowTarget option
        Message: PresentedMessage
    }

[<RequireQualifiedAccess>]
type HumanRejection =
    | Input of HumanAdvice * HumanInputIssue list
    | Conflict of HumanAdvice * actualRevision: Revision * HumanDocument
    | Refused of HumanAdvice

[<RequireQualifiedAccess>]
type HumanReadOutcome =
    | Succeeded of HumanDocument
    | Rejected of HumanRejection
    | Failed of CoreFault

type HumanReadReply = { Outcome: HumanReadOutcome }

/// The transport envelope owns correlation; each success has a single HUMAN document.
type HumanOperationReply<'outcome> =
    {
        OperationId: System.Guid
        Outcome: 'outcome
    }

[<RequireQualifiedAccess>]
type HumanPreviewResult =
    | Reviewed of HumanReview
    | AlreadyAccepted of HumanDocument
    | Rejected of HumanRejection
    | Failed of CoreFault

[<RequireQualifiedAccess>]
type HumanExecuteResult =
    | Accepted of HumanDocument
    | AlreadyAccepted of HumanDocument
    | Rejected of HumanRejection
    | Failed of CoreFault
    | ReceiptUnavailable
    | OutcomeUnknown
    | CommittedUnanchored

[<RequireQualifiedAccess>]
type HumanLookupResult =
    | Accepted of HumanDocument * byRequester: bool
    | Pending of finalAt: System.DateTimeOffset * HumanDocument
    | NotAccepted of HumanDocument
    | Rejected of HumanRejection
    | Failed of CoreFault

module HumanDocument =
    let create
        subject
        screen
        actions
        links
        cursor
        basis
        disclosure
        (history: HistoryAccess option)
        =
        if not (List.forall Affordance.valid actions) then
            invalidArg (nameof actions) "A document requires valid declared input controls."

        match subject with
        | DocumentSubject.Requester identity when identity.State = RequesterKind.Active ->
            if
                identity.InstallationId.IsNone
                || identity.ActorId.IsNone
                || basis = ObservationBasis.Unavailable
            then
                invalidArg
                    (nameof subject)
                    "An active requester requires its authenticated identity and observation basis."
        | _ -> ()

        let controls = actions @ Screen.affordances screen

        if
            List.contains
                disclosure
                [ HumanDisclosure.Withheld; HumanDisclosure.Erased; HumanDisclosure.None ]
            && not controls.IsEmpty
        then
            invalidArg (nameof disclosure) "Undisclosed resources cannot retain authoring controls."

        if
            history.IsSome
            && (match subject with
                | DocumentSubject.Case _ -> false
                | _ -> true)
        then
            invalidArg (nameof history) "History access belongs only to a case document."

        {
            Subject = subject
            Screen = screen
            Actions = actions
            Links = links
            NextCursor = cursor
            Basis = basis
            Disclosure = disclosure
            History = history
            AttachmentObservation = None
        }

    let observeAttachments caseId sequence document =
        { document with
            AttachmentObservation = Some { CaseId = caseId; Sequence = sequence }
        }

    let empty disclosure =
        create
            DocumentSubject.List
            (Screen.create [])
            []
            []
            None
            ObservationBasis.Unavailable
            disclosure
            None

    let internal snapshot basis screen subject actions links cursor disclosure history =
        create
            subject
            screen
            actions
            links
            cursor
            (ObservationBasis.Snapshot basis)
            disclosure
            history

    let internal listPage basis screen cursor =
        snapshot basis screen DocumentSubject.List [] [] cursor HumanDisclosure.Current None

module HumanReadReply =
    let classify (reply: HumanReadReply) =
        match reply.Outcome with
        | HumanReadOutcome.Succeeded _ -> ReplyKind.Succeeded
        | HumanReadOutcome.Rejected _ -> ReplyKind.Rejected
        | HumanReadOutcome.Failed _ -> ReplyKind.Failed

    let fault (reply: HumanReadReply) =
        match reply.Outcome with
        | HumanReadOutcome.Failed value -> Some value
        | HumanReadOutcome.Succeeded _
        | HumanReadOutcome.Rejected _ -> None

/// Operational uncertainty has no ledger identity or automatic retry meaning.
[<RequireQualifiedAccess>]
type HumanSessionTerminationResult =
    | Succeeded of self: bool * HumanDocument
    | RetirementConfirmed of HumanDocument
    | Rejected of HumanRejection
    | Failed of CoreFault
    | OutcomeUnknown of HumanDocument
