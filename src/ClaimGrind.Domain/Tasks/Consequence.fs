namespace ClaimGrind.Domain

/// Task consequence is independent of a caller's current access.
[<RequireQualifiedAccess>]
type Consequence =
    | Routine
    | Stewardship
    | Irreversible

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module Consequence =
    let vocabulary =
        Vocabulary.ofUnion<Consequence> "consequence" TokenCasing.ScreamingSnake None

[<RequireQualifiedAccess>]
type TaskReview =
    | Required
    | Implicit

module TaskReview =
    let vocabulary =
        Vocabulary.ofUnion<TaskReview> "review" TokenCasing.ScreamingSnake None

/// What a command does to the ways people get in, and to whom records and mail are attributed.
[<RequireQualifiedAccess>]
type AccessEffect =
    | Unaffected
    /// Gives, restores or removes access.
    | Access
    /// Moves an account to another sign-in, or changes the name on records or where mail goes.
    | Identity
