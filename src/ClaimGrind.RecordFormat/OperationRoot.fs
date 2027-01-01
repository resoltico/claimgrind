namespace ClaimGrind.RecordFormat

open ClaimGrind.ValueFormat
open System
open System.Buffers
open System.Buffers.Binary
open System.Security.Cryptography
open System.Text
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type OperationRootProblem =
    | Structure of OperationStructureProblem
    | PublicMetadata of DecodeProblem
    | EffectOrdinals
    | Hash

type OperationRoot =
    private
        {
            StructureValue: OperationStructure
            HashValue: EntryHash
        }

    member this.Structure = this.StructureValue
    member this.Header = this.StructureValue.Header
    member this.Hash = this.HashValue
    member this.Position = LedgerPosition.create this.Header.Sequence this.HashValue

module OperationRoot =
    [<Literal>]
    let MaximumPublicMetadataBytes = 65536

    let structureValue (root: OperationRoot) =
        OperationPublicCodecs.structure.Write(root.Structure.Binding, root.Structure.Retained)

    let structureBytes root =
        structureValue root |> CanonicalWriter.bytes

    let effectValues (root: OperationRoot) =
        root.Structure.Effects
        |> List.mapi (fun index effect ->
            index, (OperationPublicCodecs.effect root.Header index).Write effect)

    let effectBytes root =
        effectValues root
        |> List.map (fun (index, value) -> index, CanonicalWriter.bytes value)

    /// The operation hash: SHA-256 over the same frames OperationFrames defines, appended in order
    /// without building the framed bytes.
    let private hash (value: OperationStructure) =
        let header = value.Header
        use sha = IncrementalHash.CreateHash HashAlgorithmName.SHA256
        let scratch = Array.zeroCreate<byte> 16
        let encoded = ArrayBufferWriter<byte>(1024)

        let u32 (number: uint32) =
            BinaryPrimitives.WriteUInt32BigEndian(scratch.AsSpan(0, 4), number)
            sha.AppendData(scratch, 0, 4)

        let i64 (number: int64) =
            BinaryPrimitives.WriteInt64BigEndian(scratch.AsSpan(0, 8), number)
            sha.AppendData(scratch, 0, 8)

        let tag (value: byte) =
            scratch[0] <- value
            sha.AppendData(scratch, 0, 1)

        let uuid (value: Guid) =
            let mutable written = 0

            if not (value.TryWriteBytes(scratch.AsSpan(), true, &written)) then
                invalidOp "A UUID is sixteen bytes."

            sha.AppendData(scratch, 0, 16)

        let framed (bytes: byte array) =
            u32 (uint32 bytes.Length)
            sha.AppendData bytes

        let canonical json =
            encoded.Clear()
            CanonicalWriter.writeTo encoded json
            u32 (uint32 encoded.WrittenCount)
            sha.AppendData encoded.WrittenSpan

        framed (Encoding.UTF8.GetBytes "ClaimGrind.Operation")
        u32 (uint32 InstallationFormat.Current)
        framed (Encoding.UTF8.GetBytes InstallationFormat.Identity)
        uuid header.InstallationId
        i64 (Sequence.value header.Sequence)
        sha.AppendData(EntryHash.toBytes header.PreviousHash)
        uuid (OperationId.value header.OperationId)

        match header.Authority with
        | Authority.Actor actor ->
            tag 1uy
            uuid (ActorId.value actor)
        | Authority.Operator -> tag 2uy

        i64 header.RecordedAt.UtcTicks

        match header.BusinessDate with
        | None -> tag 0uy
        | Some date ->
            tag 1uy
            u32 (uint32 date.DayNumber)

        framed (Encoding.UTF8.GetBytes(TaskId.token value.Task))
        canonical (BindingCodecs.binding.Write value.Binding)
        canonical (InputMapCodecs.stored.Write value.Retained)
        u32 (uint32 value.Effects.Length)

        value.Effects
        |> List.iteri (fun index effect ->
            u32 (uint32 index)
            canonical ((OperationPublicCodecs.effect header index).Write effect))

        u32 (uint32 value.Compartments.Length)

        for compartment in value.Compartments do
            framed (CompartmentDescriptor.bytes compartment.Descriptor)
            sha.AppendData compartment.Commitment

        sha.GetHashAndReset()

    let private bind structure =
        {
            StructureValue = structure
            HashValue = hash structure |> EntryHash.ofBytes |> Option.get
        }

    let private declared (structure: OperationStructure) =
        match ClaimGrind.Domain.Tasks.Registry.findDeclaration structure.Task with
        | None -> Ok()
        | Some declaration ->
            let aggregate =
                match structure.Effects.Head.Change.Aggregate with
                | AggregateReference.Family _ -> AggregateKind.Family
                | AggregateReference.Person _ -> AggregateKind.Person

            if aggregate <> declaration.Aggregate then
                Error(OperationRootProblem.Structure OperationStructureProblem.Task)
            elif not (BindingCodecs.matches declaration structure.Binding) then
                Error(OperationRootProblem.Structure OperationStructureProblem.Binding)
            elif
                InputMapCodecs.partition InputRetention.Retained declaration structure.Retained
                <> structure.Retained
            then
                Error(OperationRootProblem.Structure OperationStructureProblem.Inputs)
            elif InputMapCodecs.hasErasable declaration && structure.Compartments.IsEmpty then
                Error(OperationRootProblem.Structure OperationStructureProblem.Compartments)
            else
                Ok()

    let append header task binding retained effects compartments =
        OperationStructure.append header task binding retained effects compartments
        |> Result.mapError OperationRootProblem.Structure
        |> Result.bind (fun structure ->
            declared structure
            |> Result.bind (fun () ->
                let publicBytes =
                    OperationPublicCodecs.structure.Write(structure.Binding, structure.Retained)
                    |> CanonicalWriter.bytes

                let effectsTooLarge =
                    structure.Effects
                    |> List.mapi (fun index effect ->
                        (OperationPublicCodecs.effect header index).Write effect
                        |> CanonicalWriter.bytes)
                    |> List.exists (fun bytes -> bytes.Length > MaximumPublicMetadataBytes)

                if publicBytes.Length > MaximumPublicMetadataBytes || effectsTooLarge then
                    Error(
                        OperationRootProblem.PublicMetadata
                            {
                                Field = "$"
                                Message = "Public metadata exceeds the supported byte bound."
                            }
                    )
                else
                    Ok(bind structure)))

    let private read codec bytes =
        Codec.decode MaximumPublicMetadataBytes codec bytes
        |> Result.mapError (fun problem ->
            OperationRootProblem.PublicMetadata
                {
                    Field = problem.Path
                    Message = ProblemReason.text problem.Reason
                })

    let restore
        (header: OperationHeader)
        taskToken
        structureBytes
        (effectRows: (int * byte array) list)
        compartments
        expectedHash
        =
        if header.Sequence < Sequence.first then
            Error(OperationRootProblem.Structure OperationStructureProblem.Header)
        elif
            effectRows.IsEmpty
            || effectRows.Length > OperationStructure.MaximumEffects
            || (effectRows |> List.map fst) <> [ 0 .. effectRows.Length - 1 ]
        then
            Error OperationRootProblem.EffectOrdinals
        else
            OperationPublicCodecs.task.Read "$.task" (JsonValue.String taskToken)
            |> Result.mapError (fun problem ->
                OperationRootProblem.PublicMetadata
                    {
                        Field = problem.Path
                        Message = ProblemReason.text problem.Reason
                    })
            |> Result.bind (fun task ->
                read OperationPublicCodecs.structure structureBytes
                |> Result.bind (fun (binding, retained) ->
                    effectRows
                    |> List.map (fun (index, bytes) ->
                        read (OperationPublicCodecs.effect header index) bytes)
                    |> List.fold
                        (fun current next ->
                            current
                            |> Result.bind (fun current ->
                                next |> Result.map (fun next -> next :: current)))
                        (Ok [])
                    |> Result.bind (fun effects ->
                        OperationStructure.create
                            header
                            task
                            binding
                            retained
                            (List.rev effects)
                            compartments
                        |> Result.mapError OperationRootProblem.Structure)))
            |> Result.bind (fun structure ->
                declared structure |> Result.map (fun () -> bind structure))
            |> Result.bind (fun root ->
                if root.Hash = expectedHash then
                    Ok root
                else
                    Error OperationRootProblem.Hash)
