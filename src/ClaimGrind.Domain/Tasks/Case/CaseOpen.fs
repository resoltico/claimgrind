module internal ClaimGrind.Domain.Tasks.Case.Open

open ClaimGrind.Domain
open ClaimGrind.Domain.Aggregates
open ClaimGrind.Domain.Changes
open ClaimGrind.Domain.Inputs
open ClaimGrind.Domain.Tasks
open ClaimGrind.Domain.Tasks.Declarations
open ClaimGrind.Domain.Tasks.Party

let declaration =
    create
        "case.open"
        AggregateKind.Family
        ActSubject.Case
        true
        ActFamily.Business
        Consequence.Routine
        AccessEffect.Unaffected
        [ Capability.Register ]
        (operation :: revision :: group TaskInputMode.Optional RecordGroup.Registration)
        [ PartyTasks.collection ]

let private capability = List.exactlyOne declaration.Capabilities

// Opening has no existing case to conceal. A verified requester can be told
// which installation permission is required without disclosing an item.
let private registrationPermission hasCapability =
    if hasCapability capability then
        Ok()
    else
        Error(Refusal.Access(AccessRefusal.NotAuthorized capability))

let private authorize principal access =
    if Access.validActor principal access then
        registrationPermission (fun required ->
            Access.can principal access required Scope.Installation)
    else
        Error FamilyRules.unavailable

let private maintenanceAvailability active =
    if active then Error Refusal.RegisterMaintenance else Ok()

let private refusal =
    function
    | Ok() -> None
    | Error blocked -> Some blocked

let private entryRefusal hasInstallationCapability maintenance =
    registrationPermission hasInstallationCapability
    |> Result.bind (fun () -> maintenanceAvailability maintenance)
    |> refusal

let private facts admit inputs =
    CaseParsing.registration admit (CaseParsing.values inputs)

let editableInputs = TaskDeclaration.editableInputs declaration

let availability (environment: FamilyEnvironment) (state: DecisionFacts option) binding =
    let blocked =
        authorize environment.RequesterPrincipal environment.Requester
        |> Result.bind (fun () ->
            match binding with
            | Binding.CaseNew expected when expected = Revision.zero && state.IsNone ->
                maintenanceAvailability environment.Maintenance
            | Binding.CaseNew expected when expected <> Revision.zero ->
                Error(Refusal.revisionConflict Revision.zero)
            | _ -> Error FamilyRules.unavailable)
        |> refusal

    let available = Declarations.availability declaration blocked

    { available with
        Applicable = available.Applicable && state.IsNone
    }

let private gates
    (context: TaskContext)
    (environment: FamilyEnvironment)
    (state: DecisionFacts option)
    expected
    syntaxValid
    =
    let decision =
        { context.Decision with
            Access = environment.Requester
            Maintenance = environment.Maintenance
        }

    (if decision.Principal = environment.RequesterPrincipal then
         authorize environment.RequesterPrincipal environment.Requester
     else
         Error FamilyRules.unavailable)
    |> Result.bind (fun () -> DecisionContext.lifetime decision context.Stamp.OperationId)
    |> Parsing.reject
    |> Result.bind (fun () ->
        if syntaxValid && state.IsSome then
            Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
        else
            DecisionContext.maintenance decision |> Parsing.reject)
    |> Result.bind (fun () ->
        if syntaxValid && expected <> Revision.zero then
            Error(Rejection.Refused(Refusal.revisionConflict Revision.zero))
        else
            Ok())

let private opening context registration parties =
    {
        Context = context
        Registration = registration
        Parties = parties
    }

let private combine facts rows =
    match facts, rows with
    | Ok registration, Ok parties -> Ok(registration, parties)
    | Error(Rejection.Input first), Error(Rejection.Input last) ->
        let issues = TaskInputIssues.toList first @ TaskInputIssues.toList last
        Error(Rejection.Input(TaskInputIssues.ofList issues |> Option.get))
    | Error error, _
    | _, Error error -> Error error

let private parse admit retained inputs =
    combine (facts admit inputs |> Parsing.reject) (PartyTasks.parseRows retained inputs)

let check inputs =
    match parse CaseAdmission.offline false inputs with
    | Error(Rejection.Input issues) -> TaskInputIssues.toList issues
    | _ -> []

let admit (context: TaskContext) (environment: FamilyEnvironment) state binding inputs =
    match binding, context.Decision.BusinessDate with
    | Binding.CaseNew expected, Some _ ->
        let authored =
            parse
                (CaseAdmission.fieldAdmission context.Decision None)
                (context.Decision.Lifetime = DecisionLifetime.Recorded)
                inputs

        gates context environment state expected (Result.isOk authored)
        |> Result.bind (fun () -> authored)
        |> Result.map (fun (registration, parties) -> opening context registration parties)
    | _, None -> Error(Rejection.InvalidState RecordViolation.InvalidSubjectState)
    | _ -> Error(Rejection.Refused FamilyRules.unavailable)

let reviewFacts (opening: AdmittedOpening) =
    ReviewFact.registration opening.Registration

let preview (opening: AdmittedOpening) =
    {
        OpeningReview.Case = CaseDescription.opening opening.Registration
        Parties = opening.Parties |> List.map (snd >> PartDescriptions.openingParty)
    }

let private changes (context: TaskContext) reference registration parties =
    let id = CaseId.ofOperationId context.Stamp.OperationId

    [
        { FamilyRules.change
              context
              id
              (CaseId.value id)
              Revision.first
              (PartValue.Case
                  {
                      Disposition = None
                      ReopenReason = None
                      Reference = reference
                      Lifecycle = Lifecycle.Active
                      Handling = Handling.Open
                      Content =
                          registration
                          |> Option.map (fun registration ->
                              {
                                  Registration = registration
                                  Finance = FinancialPosition.undecided
                              })
                  }) with
            NaturalKey = Option.map CaseReference.format reference
        }
        yield!
            parties
            |> List.map (fun (ordinal, party) ->
                PartyTasks.initial
                    context
                    id
                    (PartyId.derive context.Stamp.OperationId ordinal)
                    party)
    ]
    |> TaskContext.changes context

let private issuance reference owner =
    if reference <> CaseReference.canonical reference || Option.isSome owner then
        Error(Rejection.InvalidState RecordViolation.ReferenceMismatch)
    else
        Ok()

let private openingEffects reference (opening: AdmittedOpening) =
    changes
        opening.Context
        reference
        (Some opening.Registration)
        (opening.Parties |> List.map (fun (ordinal, party) -> ordinal, Some party))

let accept candidate owner opening =
    issuance candidate owner
    |> Result.map (fun () -> openingEffects (Some candidate) opening)

let private referenceEvidence (context: TaskContext) (accepted: PartChange list) =
    let id = CaseId.ofOperationId context.Stamp.OperationId

    match accepted with
    | first :: rest when
        first.Aggregate = AggregateReference.Family id
        && first.PartId = CaseId.value id
        && first.Revision = Revision.first
        && first.Stamp = context.Stamp
        && not (rest |> List.exists (fun change -> change.Kind = PartKind.Case))
        ->
        match first.Value with
        | PartValue.Case { Reference = Some reference } when
            first.NaturalKey = Some(CaseReference.format reference)
            ->
            Ok reference
        | _ -> Error(Rejection.InvalidState RecordViolation.ReferenceMismatch)
    | _ -> Error(Rejection.InvalidState RecordViolation.InvalidHistoryStart)

let replay context (environment: FamilyEnvironment) state binding inputs retainedOnly accepted =
    if retainedOnly then
        match binding with
        | Binding.CaseNew expected ->
            gates context environment state expected true
            |> Result.bind (fun () ->
                referenceEvidence context accepted
                |> Result.bind (fun candidate ->
                    issuance candidate (environment.ReferenceOwner candidate)
                    |> Result.map (fun () ->
                        changes
                            context
                            (Some candidate)
                            None
                            (PartyTasks.rows inputs |> List.map (fun row -> row.Ordinal, None)))))
        | _ -> Error(Rejection.Refused FamilyRules.unavailable)
    else
        admit context environment state binding inputs
        |> Result.bind (fun opening ->
            referenceEvidence context accepted
            |> Result.bind (fun candidate ->
                accept candidate (environment.ReferenceOwner candidate) opening))

let task =
    {
        OpeningTask.Declaration = declaration
        EntryRefusal = entryRefusal
        Authorize = fun principal access _ _ -> authorize principal access
        Check = check
        Availability = availability
        EditableInputs = editableInputs
        Admit = admit
        Preview = preview
        EffectsWithoutReference = openingEffects None
        Accept = accept
        Replay = replay
    }
