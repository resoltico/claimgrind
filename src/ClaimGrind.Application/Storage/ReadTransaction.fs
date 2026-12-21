namespace ClaimGrind.Application.Storage

open System
open System.Threading
open Npgsql
open ClaimGrind.Application
open ClaimGrind.Application.Reads
open ClaimGrind.Domain

/// A case witness from a successful preparation, scoped to this export request.
type internal PreparedCaseWitness =
    {
        Generation: string
        Selection: CaseSelection
        Digest: string
    }

/// A provider snapshot and its supplied observation instant, scoped to one store callback.
type internal ReadTx
    (
        connection: NpgsqlConnection,
        installation: Installation,
        cipher: InstallationCipher,
        observedAt: DateTimeOffset,
        token: CancellationToken,
        requesterResolved: ActorId -> unit,
        ?export: bool * (string -> unit),
        ?preparedCaseWitness: PreparedCaseWitness
    ) =
    member this.ForExport(paged, observeTraversal, ?preparedCaseWitness) =
        let export =
            ReadTx(
                connection,
                installation,
                cipher,
                observedAt,
                token,
                requesterResolved,
                export = (paged, observeTraversal),
                ?preparedCaseWitness = preparedCaseWitness
            )

        export.Credential <- this.Credential
        export

    /// Whether this transaction sees ledger entries it has not committed.
    abstract SeesUncommitted: bool
    default _.SeesUncommitted = false

    member val Credential: (PrincipalKey * VerifiedCredential) option = None with get, set
    /// Every transaction names who observes the requester it resolves; there is no default.
    member _.RequesterResolved = requesterResolved

    member _.PreparedCaseWitness = preparedCaseWitness
    member val ObservedCaseWitness: PreparedCaseWitness option = None with get, set

    member _.ExportSnapshot = export.IsSome
    member _.PagedExport = export |> Option.exists fst

    member _.ObserveExportTraversal(witness) =
        export |> Option.iter (fun (_, observe) -> observe witness)

    member _.Connection = connection
    member _.InstallationId = installation.InstallationId
    member _.Cipher = cipher
    member _.CancellationToken = token
    member val ObservedAt = observedAt with get, set
