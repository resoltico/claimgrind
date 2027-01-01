namespace ClaimGrind.RecordFormat

open ClaimGrind.ValueFormat
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Json

/// Closed retained structure; part value grammar is owned by its codec pair.
module OperationPublicCodecs =
    open Codec
    open ValueScalars

    let task =
        text
        |> interpret
            (fun path value ->
                TaskId.tryParse value
                |> Option.map Ok
                |> Option.defaultValue (
                    Error
                        {
                            Path = path
                            Reason = ProblemReason.Rejected "Invalid task token."
                        }
                ))
            TaskId.token
        |> named "TaskToken"

    let structure =
        (record (fun binding retained -> binding, retained): Fields<Binding * InputMap, _>)
        |> field "binding" fst BindingCodecs.binding
        |> field "retained" snd InputMapCodecs.stored
        |> build

    let descriptor =
        (record CompartmentDescriptor.create: Fields<CompartmentDescriptor, _>)
        |> field "ordinal" _.Ordinal (integer 0L 1L |> map int int64)
        |> field "owner" _.Owner PartCodecs.owner
        |> buildResult (fun path _ ->
            {
                Path = path
                Reason = ProblemReason.Rejected "Invalid compartment descriptor."
            })

    let private partIdentity kind =
        (record (fun _ id -> id): Fields<System.Guid, _>)
        |> field "kind" (fun _ -> kind) (VocabularyCodec.select ((=) kind) PartKind.vocabulary)
        |> field "id" id uuid
        |> build

    /// An effect's stored members, before its header supplies the position and stamp.
    type private EffectMembers =
        {
            Aggregate: AggregateReference
            PartId: System.Guid
            Revision: Revision
            NaturalKey: string option
            Value: PartValue
            Erases: CompartmentOwner option
            Compartment: int option
        }

    let private missingValue = "Missing retained part value or invalid position."

    /// Built once: the members' grammar does not depend on the header, and building a record
    /// codec for every part kind per stored effect dominated ledger restoration.
    let private effectMembers =
        let codec kind =
            (record
                (fun
                    aggregate
                    identity
                    revision
                    naturalKey
                    retained
                    erases
                    (compartment: int option) ->
                    let retained =
                        retained
                        |> Option.orElse (
                            if kind = PartKind.Work then
                                Some(PartValue.Work None)
                            else
                                None
                        )

                    match retained with
                    | Some retained ->
                        Ok
                            {
                                Aggregate = aggregate
                                PartId = identity
                                Revision = revision
                                NaturalKey = naturalKey
                                Value = PartCodecs.withCompartment compartment.IsSome retained
                                Erases = erases
                                Compartment = compartment
                            }
                    | None -> Error missingValue)
            : Fields<EffectMembers, _>)
            |> field "aggregate" _.Aggregate PartCodecs.aggregate
            |> field "part" _.PartId (partIdentity kind)
            |> field "revision" _.Revision (revision 1L)
            |> optionalField "naturalKey" _.NaturalKey text
            |> optionalField
                "retained"
                (fun value -> if kind = PartKind.Work then None else Some value.Value)
                (PartCodecs.retained kind)
            |> optionalField "erases" _.Erases PartCodecs.owner
            |> optionalField "compartment" _.Compartment (integer 0L 1L |> map int int64)
            |> buildResult Problem.rejected
            |> named ("PartEffect." + PartKind.token kind)

        Vocabulary.all PartKind.vocabulary
        |> List.map (fun kind ->
            branch
                id
                (fun (value: EffectMembers) ->
                    if PartValue.kind value.Value = kind then
                        Some value
                    else
                        None)
                (codec kind))
        |> choice "PartEffect"

    let effect (header: OperationHeader) index =
        effectMembers
        |> interpret
            (fun path (members: EffectMembers) ->
                match EffectPosition.create header.Sequence index with
                | Some position ->
                    Ok
                        {
                            RecordedPart.Change =
                                {
                                    Aggregate = members.Aggregate
                                    PartId = members.PartId
                                    Revision = members.Revision
                                    NaturalKey = members.NaturalKey
                                    Value = members.Value
                                    Erases = members.Erases
                                    Stamp =
                                        {
                                            Position = position
                                            OperationId = header.OperationId
                                            Authority = header.Authority
                                            RecordedAt = header.RecordedAt
                                        }
                                }
                            Compartment = members.Compartment
                        }
                | None -> Error(Problem.rejected path missingValue))
            (fun (value: RecordedPart) ->
                {
                    Aggregate = value.Change.Aggregate
                    PartId = value.Change.PartId
                    Revision = value.Change.Revision
                    NaturalKey = value.Change.NaturalKey
                    Value = value.Change.Value
                    Erases = value.Change.Erases
                    Compartment = value.Compartment
                })
