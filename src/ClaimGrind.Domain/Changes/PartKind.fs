namespace ClaimGrind.Domain.Changes

open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type PartKind =
    | Case
    | Payment
    | Work
    | Reminder
    | Note
    | Attachment
    | Party
    | Link
    | Person

module PartKind =
    let vocabulary = Vocabulary.ofUnion<PartKind> "part" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary
