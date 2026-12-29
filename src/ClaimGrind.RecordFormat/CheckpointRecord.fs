namespace ClaimGrind.RecordFormat

open ClaimGrind.ValueFormat
open System
open ClaimGrind.Domain
open ClaimGrind.Json

/// Operator custody supplies trust; this closed format only admits the evidence's structure.
module CheckpointRecord =
    open Codec

    [<Literal>]
    let MaximumBytes = 4096

    let private hash =
        patternedText 64 64 "^[0-9a-f]{64}$" None
        |> map
            (Convert.FromHexString >> EntryHash.ofBytes >> Option.get)
            (EntryHash.toBytes >> Convert.ToHexStringLower)

    let codec =
        (record (fun installation sequence hash frontier ->
            InstallationCheckpoint.create
                installation
                (LedgerPosition.create sequence hash)
                frontier
            |> Option.map Ok
            |> Option.defaultValue (Error()))
        : Fields<InstallationCheckpoint, _>)
        |> field "installationId" _.InstallationId uuid
        |> field
            "operationSequence"
            (fun checkpoint -> checkpoint.Position.Sequence)
            (integer 0L SafeInteger.Maximum
             |> map (Sequence.create >> Option.get) Sequence.value)
        |> field "operationHash" (fun checkpoint -> checkpoint.Position.EntryHash) hash
        |> field "expiredBefore" _.ExpiredBefore (nullable CutoffInstant.codec)
        |> buildResult (fun path () ->
            {
                Path = path
                Reason = ProblemReason.Rejected "Invalid installation checkpoint."
            })
        |> named "InstallationCheckpoint"

    let encode checkpoint =
        codec.Write checkpoint |> CanonicalWriter.bytes

    let decode bytes = Codec.decode MaximumBytes codec bytes
