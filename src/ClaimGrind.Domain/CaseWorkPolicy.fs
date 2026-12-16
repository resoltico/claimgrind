namespace ClaimGrind.Domain

/// Use actual transaction facts for admission; read offers are only an observation of this policy.
module CaseWorkPolicy =
    let parentRefusal (snapshot: CaseSnapshot) =
        match snapshot.State with
        | CaseState.Erased -> Some(CaseRefusal.NotOffered CaseRequirement.NotErased)
        | CaseState.Voided _ -> Some(CaseRefusal.NotOffered CaseRequirement.Active)
        | CaseState.Active _ -> None

    let assignmentRefusal (snapshot: CaseSnapshot) =
        parentRefusal snapshot
        |> Option.orElseWith (fun () ->
            if
                CaseState.fields snapshot.State
                |> Option.exists (fun fields -> fields.Status = CaseStatus.Opened)
            then
                None
            else
                Some(CaseRefusal.NotOffered CaseRequirement.Open))

    let authorize principal actor caseId =
        Access.requireCaseCapability principal actor caseId Capability.ManageCaseWork

    let canEdit principal actor maintenance (snapshot: CaseSnapshot) =
        not maintenance
        && (parentRefusal snapshot).IsNone
        && Result.isOk (authorize principal actor snapshot.CaseId)

    let eligibleAssignee principal actor caseId =
        Access.eligibleAssignee principal actor caseId

    let canAssign principal actor maintenance (snapshot: CaseSnapshot) =
        canEdit principal actor maintenance snapshot
        && (assignmentRefusal snapshot).IsNone
