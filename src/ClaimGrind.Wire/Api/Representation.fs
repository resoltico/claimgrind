namespace ClaimGrind.Wire

open System
open ClaimGrind.Domain
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type Representation =
    | Human
    | Data

module Representation =
    [<Literal>]
    let HeaderName = "ClaimGrind-Representation"

    let vocabulary =
        Vocabulary.ofUnion<Representation> "representation" TokenCasing.ScreamingSnake None

    let token = Vocabulary.token vocabulary
    let defaultSelection = Representation.Data

    let select =
        function
        | None -> Ok defaultSelection
        | Some [ value: string ] ->
            match value.Trim(' ', '\t') |> Vocabulary.tryParse vocabulary with
            | Some representation -> Ok representation
            | None -> Error()
        | Some _ -> Error()

/// The response representation cannot combine a HUMAN document with a DATA projection.
[<RequireQualifiedAccess>]
type RepresentationReply<'human, 'data> =
    | Human of 'human
    | Data of 'data

module RepresentationReply =
    let representation =
        function
        | RepresentationReply.Human _ -> Representation.Human
        | RepresentationReply.Data _ -> Representation.Data

    let matches expected reply = representation reply = expected

    let fold human data =
        function
        | RepresentationReply.Human value -> human value
        | RepresentationReply.Data value -> data value

module RepresentationCodecs =
    let private representedReply name humanName human data =
        Codec.choice
            name
            [
                Codec.branch
                    RepresentationReply.Human
                    (function
                    | RepresentationReply.Human value -> Some value
                    | RepresentationReply.Data _ -> None)
                    (human
                     |> Codec.withLiteral
                         "representation"
                         (Representation.token Representation.Human)
                     |> Codec.named humanName)
                Codec.branch
                    RepresentationReply.Data
                    (function
                    | RepresentationReply.Data value -> Some value
                    | RepresentationReply.Human _ -> None)
                    (data
                     |> Codec.withLiteral
                         "representation"
                         (Representation.token Representation.Data)
                     |> Codec.named (name + ".DATA"))
            ]

    let reply name human data =
        representedReply name (name + ".HUMAN") human data

    let readReply name human data =
        representedReply name "HumanReadReply" human data
