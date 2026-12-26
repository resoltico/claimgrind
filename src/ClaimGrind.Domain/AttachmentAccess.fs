namespace ClaimGrind.Domain

/// Why the content of an attachment may not be shown. The list of a case's attachments answers from
/// the same reasons, so an attachment that it still offers may stay open.
[<RequireQualifiedAccess>]
type AttachmentBarrier =
    /// The case is absent, or the person may not read it.
    | CaseUnreadable
    | CaseErased
    /// The case holds no such attachment, or it was withdrawn.
    | NotHeld
    /// The verified bytes match no kind that can be shown.
    | NoPreview

/// Current content access and reviewed changes use the same case-scoped capabilities.
module AttachmentAccess =
    let read principal access (snapshot: CaseSnapshot) =
        if snapshot.State = CaseState.Erased then
            Error AttachmentBarrier.CaseErased
        elif not (Access.can principal access Capability.ReadCase (Scope.Case snapshot.CaseId)) then
            Error AttachmentBarrier.CaseUnreadable
        else
            Ok()

    let current principal access (snapshot: CaseSnapshot) latest =
        read principal access snapshot
        |> Result.bind (fun () ->
            match latest with
            | Some(AttachmentEffect.Added(_, Some descriptor)) -> Ok descriptor
            | _ -> Error AttachmentBarrier.NotHeld)
