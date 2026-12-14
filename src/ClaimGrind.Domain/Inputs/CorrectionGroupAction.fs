namespace ClaimGrind.Domain

[<RequireQualifiedAccess>]
type CorrectionGroupAction = | Clear

/// Closed operation vocabulary; names and payload kinds belong to the core, not a renderer.
module CorrectionGroupAction =
    let vocabulary =
        Vocabulary.ofUnion<CorrectionGroupAction> "correction" TokenCasing.ScreamingSnake None

    let all = Vocabulary.all vocabulary
    let token = Vocabulary.token vocabulary
