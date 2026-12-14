namespace ClaimGrind.Application.Contracts

open ClaimGrind.Domain



[<RequireQualifiedAccess>]
type CoreFault =
    | InternalError
    | StoreUnavailable
    | StoreIntegrityError
    | SchemaMismatch
    | OperationContentConflict

[<CompilationRepresentation(CompilationRepresentationFlags.ModuleSuffix)>]
module CoreFault =
    let vocabulary =
        Vocabulary.ofUnion<CoreFault> "fault" TokenCasing.ScreamingSnake (Some "CORE_")

    let all = Vocabulary.entries vocabulary
    let token = Vocabulary.token vocabulary
