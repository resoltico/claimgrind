module ClaimGrind.Tests.OperationRootTests

open ClaimGrind.ValueFormat
open System
open System.Text
open Expecto
open ClaimGrind.Domain
open ClaimGrind.Domain.Changes
open ClaimGrind.Json
open ClaimGrind.RecordFormat
open ClaimGrind.Tests.RecordBuilders

let private restoreWith header task structure effects compartments hash =
    OperationRoot.restore header task structure effects compartments hash

let private read (bytes: byte array) =
    StrictJson.read Int32.MaxValue bytes |> required

let private setMember name value =
    function
    | JsonValue.Object members ->
        JsonValue.Object((name, value) :: (members |> List.filter (fst >> (<>) name)))
    | _ -> failtest "Expected object mutation witness."

[<Tests>]
let tests =
    testList
        "format 5 operation roots"
        [
            testCase
                "independently framed public metadata derives the literal format 5 digest"
                (fun () ->
                    let record = publicRecord ()
                    let root = record.Root
                    // Independent Python struct/uuid/hashlib calculation: 591 bytes, .NET UTC ticks below.
                    Expect.equal
                        root.Header.RecordedAt.UtcTicks
                        639297792000000000L
                        "Timestamp frame"

                    Expect.equal
                        (EntryHash.toBytes root.Hash |> Convert.ToHexStringLower)
                        "7a1e841bc2bae7b1a83c392611a81c88027e2a3d52a1c578f85265aaf2599f03"
                        "Literal SHA-256 vector"

                    Expect.equal
                        (OperationRoot.structureBytes root |> Encoding.UTF8.GetString)
                        """{"binding":{"actorId":"00000000-0000-7000-8000-000000000002","expectedRevision":1,"kind":"PEOPLE"},"retained":{"collections":{}}}"""
                        "Hand-authored canonical structure"

                    Expect.equal
                        (OperationRoot.effectBytes root
                         |> List.exactlyOne
                         |> snd
                         |> Encoding.UTF8.GetString)
                        """{"aggregate":{"id":"00000000-0000-7000-8000-000000000002","kind":"PERSON"},"erases":{"id":"00000000-0000-7000-8000-000000000002","kind":"PROFILE"},"part":{"id":"00000000-0000-7000-8000-000000000002","kind":"PERSON"},"retained":{"enabled":true,"grants":[]},"revision":2}"""
                        "Hand-authored canonical effect"

                    Expect.equal (restore root) (Ok root) "Public-only root restores"

                    let publishedFormat1 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "c2d1eaa8703d81fb95baa75aa4c81b1cc4dfad254b70798434a362ca646a0242"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            publishedFormat1)
                        "A published format-1 root cannot restore under format 5"

                    // The same metadata under an earlier unreleased format 3 build, whose trail is unsigned.
                    let unsignedTrail =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "7d87d6b5f0310130e95addea492e1e7536a57fb79c3fbbb39b94255a301cf31c"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            unsignedTrail)
                        "A root from a build with an unsigned disclosure trail cannot restore"

                    // The same public metadata under the unsigned format 2 framing.
                    let unsignedFormat2 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "9c079dfe13273cc0081e3fd840dae1b886309d7584e6e374874e37c23ff8601e"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            unsignedFormat2)
                        "A format-2 root cannot restore under format 5"

                    let earlierFormat13 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "cb052f7d180e9ff13846e852c8bf214de6817a44f6d5553adbb798b894f797c7"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            earlierFormat13)
                        "The published format-13 root cannot restore"

                    let precedingFormat14 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "ad6b68ef5b0f6e120c999f3fe86172ffe070b7d22d7bdcf8066f7d166eb89174"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            precedingFormat14)
                        "The preceding development format-14 root cannot restore"

                    // The same contents under the preceding development identity
                    // claimgrind-format-5-witness-anchor, by the same independent calculation.
                    let precedingWitnessAnchor =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "6fd11f6b22e2568c1eeb49e1159b63c9b99e4cb4fdfe67b1db1472e2540fed7e"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            precedingWitnessAnchor)
                        "The preceding development format-5 root cannot restore"

                    // The same contents under the preceding development identity
                    // claimgrind-format-6-attributed-anchor, by the same independent calculation.
                    let precedingAttributedAnchor =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "bc05444db79b771df6fc288c23bb261bf5f4102b53a5c5df94fe57d51420c7a0"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            precedingAttributedAnchor)
                        "The preceding development format-6 root cannot restore"

                    // The same contents under the preceding development identity
                    // claimgrind-format-7-signed-disclosure-link, by the same independent calculation.
                    let precedingSignedLink =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "fcd248dc89e907ccb1223acfea2a3f33f9d284070a4912229389340271100d49"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            precedingSignedLink)
                        "The preceding development format-7 root cannot restore"

                    // The same contents under the preceding development identity
                    // claimgrind-format-8-keyed-witness, by the same independent calculation.
                    let precedingKeyedWitness =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "4497d992868d5fb3e9fd1127c4465323270edf7d31f6e579866df5e87252e9f4"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            precedingKeyedWitness)
                        "The preceding development format-8 root cannot restore"

                    // The same contents under format 3, claimgrind-format-9-witness-administration, as
                    // releases 0.3.0 and 0.4.0 write it, by the same independent calculation.
                    let publishedFormat3 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "8d06b92b07fad2307aecc7bfc137b349e983664e76eb8cb9941dbf0c12a82aaa"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            publishedFormat3)
                        "A published format-3 root cannot restore under format 5"

                    // Release 0.5.0 writes format 4, by the same independent calculation.
                    let publishedFormat4 =
                        EntryHash.ofBytes (
                            Convert.FromHexString
                                "879d39ed26c905f06534a79592a577e099507f62d2612789670a81b465c836a1"
                        )
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            publishedFormat4)
                        "A published format-4 root cannot restore under format 5"

                    let previousGrammar =
                        Convert.FromHexString
                            "c4be13fe9a20a7f4611a0fc1ab6b990c374e47c95135542bcdd1c957298b5b22"
                        |> EntryHash.ofBytes
                        |> Option.get

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            (OperationRoot.effectBytes root)
                            []
                            previousGrammar)
                        "The published format-12 hash cannot admit the same public contents")
            testCase
                "all six part kinds restore with available or erased compartment content"
                (fun () ->
                    let records = samples ()
                    let kinds = records |> List.collect _.Changes |> List.map _.Kind |> Set.ofList

                    Expect.equal
                        kinds
                        (set
                            [
                                PartKind.Case
                                PartKind.Payment
                                PartKind.Work
                                PartKind.Reminder
                                PartKind.Note
                                PartKind.Person
                            ])
                        "Independent part inventory"

                    for record in records do
                        Expect.equal
                            (restore record.Root)
                            (Ok record.Root)
                            (TaskId.token record.Root.Structure.Task)

                        Expect.equal
                            (RetainedOperation.restore record.Root)
                            (Ok record)
                            "Available accepted values round trip"

                        let erased = clear record

                        Expect.equal
                            erased.Root.Hash
                            record.Root.Hash
                            "Erasure cannot change the root"

                        Expect.isOk (restore erased.Root) "Erased root is still hash-verifiable")
            testCase "recording metadata, task and binding cannot be reassigned" (fun () ->
                let root = (publicRecord ()).Root

                let restoreHeader header =
                    restoreWith
                        header
                        (TaskId.token root.Structure.Task)
                        (OperationRoot.structureBytes root)
                        (OperationRoot.effectBytes root)
                        root.Structure.Compartments
                        root.Hash

                for header in
                    [
                        { root.Header with
                            InstallationId = Guid.Parse "00000000-0000-4000-8000-000000000099"
                        }
                        { root.Header with
                            PreviousHash = EntryHash.zero
                        }
                        { root.Header with
                            OperationId = ClaimGrind.Tests.TaskBuilders.operation 99
                        }
                        { root.Header with
                            Authority =
                                Authority.Actor(
                                    ActorId.ofOperationId (
                                        ClaimGrind.Tests.TaskBuilders.operation 99
                                    )
                                )
                        }
                        { root.Header with
                            Authority = Authority.Operator
                        }
                        { root.Header with
                            RecordedAt = root.Header.RecordedAt.AddTicks 10L
                        }
                    ] do
                    Expect.equal
                        (restoreHeader header)
                        (Error OperationRootProblem.Hash)
                        "Header mutation reaches hash comparison"

                Expect.equal
                    (restoreWith
                        root.Header
                        "people.disable"
                        (OperationRoot.structureBytes root)
                        (OperationRoot.effectBytes root)
                        []
                        root.Hash)
                    (Error OperationRootProblem.Hash)
                    "Task is bound"

                let structure = OperationRoot.structureBytes root |> read

                let binding =
                    BindingCodecs.binding.Write(
                        Binding.People(
                            ActorId.ofOperationId (ClaimGrind.Tests.TaskBuilders.operation 99),
                            Revision.first
                        )
                    )

                let changed = setMember "binding" binding structure |> CanonicalWriter.bytes

                Expect.equal
                    (restoreWith
                        root.Header
                        (TaskId.token root.Structure.Task)
                        changed
                        (OperationRoot.effectBytes root)
                        []
                        root.Hash)
                    (Error OperationRootProblem.Hash)
                    "Binding is bound")
            testCase
                "effect contents and the descriptor remain committed after private erasure"
                (fun () ->
                    let record = personRecord ()
                    let root = record.Root
                    let rows = OperationRoot.effectBytes root

                    let changedRows =
                        rows
                        |> List.map (fun (index, bytes) ->
                            index,
                            (bytes
                             |> read
                             |> setMember "revision" (JsonValue.Integer 2L)
                             |> CanonicalWriter.bytes))

                    Expect.equal
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            changedRows
                            root.Structure.Compartments
                            root.Hash)
                        (Error OperationRootProblem.Hash)
                        "Public part revision is committed"

                    let compartment = root.Structure.Compartments.Head

                    let wrong =
                        CompartmentDescriptor.create
                            0
                            (CompartmentOwner.Profile(
                                ActorId.ofOperationId (ClaimGrind.Tests.TaskBuilders.operation 99)
                            ))
                        |> required

                    let reassigned =
                        Compartment.restore wrong compartment.Commitment None None |> required

                    Expect.equal
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            rows
                            [ reassigned ]
                            root.Hash)
                        (Error(
                            OperationRootProblem.Structure OperationStructureProblem.Compartments
                        ))
                        "Owner substitution is independently rejected by the root"

                    Expect.isOk
                        (restore (clear record).Root)
                        "Legitimate erasure is the positive control")
            testCase
                "stored effect ordinals cannot disappear, repeat, reorder or leave gaps"
                (fun () ->
                    let root = (compoundReminder ()).Root

                    let a, b =
                        match OperationRoot.effectBytes root with
                        | [ a; b ] -> a, b
                        | _ -> failtest "Expected two parts"

                    for rows in [ []; [ a; a ]; [ b; a ]; [ a; (2, snd b) ] ] do
                        Expect.equal
                            (restoreWith
                                root.Header
                                (TaskId.token root.Structure.Task)
                                (OperationRoot.structureBytes root)
                                rows
                                root.Structure.Compartments
                                root.Hash)
                            (Error OperationRootProblem.EffectOrdinals)
                            "Exact ordinal failure"

                    Expect.isError
                        (restoreWith
                            root.Header
                            (TaskId.token root.Structure.Task)
                            (OperationRoot.structureBytes root)
                            [ a ]
                            root.Structure.Compartments
                            root.Hash)
                        "A trailing member cannot disappear")
            testCase
                "unknown members and trailing bytes are refused before hash comparison"
                (fun () ->
                    let root = (publicRecord ()).Root

                    let malformed =
                        OperationRoot.structureBytes root
                        |> read
                        |> setMember "unknown" JsonValue.Null
                        |> CanonicalWriter.bytes

                    for bytes in
                        [
                            malformed
                            Array.append
                                (OperationRoot.structureBytes root)
                                (Encoding.UTF8.GetBytes "{}")
                        ] do
                        match
                            restoreWith
                                root.Header
                                (TaskId.token root.Structure.Task)
                                bytes
                                (OperationRoot.effectBytes root)
                                []
                                root.Hash
                        with
                        | Error(OperationRootProblem.PublicMetadata _) -> ()
                        | other -> failtestf "Expected structural metadata rejection: %A" other)
            testCase
                "append refuses public metadata that its own restore limit cannot read"
                (fun () ->
                    let root = (publicRecord ()).Root

                    let retained =
                        InputMap.create
                            (Map.ofList
                                [
                                    TaskInputId.Target InputTarget.Reason,
                                    InputValue.Text(
                                        String.replicate
                                            (OperationRoot.MaximumPublicMetadataBytes + 1)
                                            "x"
                                    )
                                ])
                            Map.empty
                        |> Option.get

                    match
                        OperationRoot.append
                            root.Header
                            (TaskId.ofLiteral "sample.change")
                            root.Structure.Binding
                            retained
                            root.Structure.Effects
                            []
                    with
                    | Error(OperationRootProblem.PublicMetadata _) -> ()
                    | other ->
                        failtestf
                            "Expected bounded, restorable metadata: %A"
                            (other
                             |> Result.map (fun value ->
                                 (OperationRoot.structureBytes value).Length)))
        ]
