namespace ClaimGrind.Json

open System
open System.Collections.Generic
open System.Text
open System.Text.Json
open System.Text.RegularExpressions

/// Fixed reasons and paths contain no submitted values or exception messages.
[<RequireQualifiedAccess>]
type ProblemReason =
    | MemberMissing of name: string
    | MemberUnknown
    /// The member is absent or appears more than once.
    | MemberNotSingle
    | Rejected of explanation: string

module ProblemReason =
    let text =
        function
        | ProblemReason.MemberMissing name -> "missing member " + name
        | ProblemReason.MemberUnknown -> "unexpected object member"
        | ProblemReason.MemberNotSingle -> "missing or duplicate member"
        | ProblemReason.Rejected explanation -> explanation

type Problem =
    {
        Path: string
        Reason: ProblemReason
    }

    /// A value the grammar at this path rejects, explained in fixed words.
    static member rejected path explanation =
        {
            Path = path
            Reason = ProblemReason.Rejected explanation
        }

[<RequireQualifiedAccess>]
type JsonFailureReason =
    | NotJson
    | Bom
    | Encoding
    | DuplicateKey
    | TooLarge
    | Depth
    | Number
    | Unicode
    | Schema

type JsonReadFailure =
    {
        Problem: Problem
        Kind: JsonFailureReason
    }

module StrictJson =
    [<Literal>]
    let MaximumDepth = 32

    let integerGrammar = "-?(?:0|[1-9][0-9]*)"

    let private integerToken =
        Regex("\\A" + integerGrammar + "\\z", RegexOptions.CultureInvariant)

    exception private ProfileViolation of JsonFailureReason
    exception private DuplicateMember

    let private reject reason = raise (ProfileViolation reason)

    let private text (read: unit -> string) =
        let value = read ()

        if not (JsonValue.isText value) then
            reject JsonFailureReason.Unicode

        value

    let private integer (element: JsonElement) =
        let raw = element.GetRawText()
        let lexical = integerToken.IsMatch raw

        match element.TryGetInt64() with
        | true, value when
            lexical
            && value >= -JsonValue.MaximumInteger
            && value <= JsonValue.MaximumInteger
            ->
            JsonValue.Integer value
        | _ -> reject JsonFailureReason.Number

    let rec private ofElement (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.Object ->
            let names = HashSet<string>(StringComparer.Ordinal)

            element.EnumerateObject()
            |> Seq.map (fun property ->
                let name = text (fun () -> property.Name)

                if not (names.Add name) then
                    raise DuplicateMember

                name, ofElement property.Value)
            |> Seq.toList
            |> JsonValue.Object
        | JsonValueKind.Array ->
            element.EnumerateArray() |> Seq.map ofElement |> Seq.toList |> JsonValue.Array
        | JsonValueKind.String ->
            text (fun () -> element.GetString() |> nonNull) |> JsonValue.String
        | JsonValueKind.Number -> integer element
        | JsonValueKind.True -> JsonValue.Boolean true
        | JsonValueKind.False -> JsonValue.Boolean false
        | JsonValueKind.Null -> JsonValue.Null
        | _ -> reject JsonFailureReason.Schema

    let private depthExceeded maximumDepth (bytes: byte array) =
        let mutable reader =
            Utf8JsonReader(ReadOnlySpan bytes, JsonReaderOptions(MaxDepth = maximumDepth + 1))

        let mutable exceeded = false

        try
            while not exceeded && reader.Read() do
                exceeded <-
                    reader.CurrentDepth >= maximumDepth
                    && (reader.TokenType = JsonTokenType.StartArray
                        || reader.TokenType = JsonTokenType.StartObject)

            exceeded
        with :? JsonException ->
            false

    let private readProfile maximumDepth maximumBytes admitRoot (bytes: byte array) =
        let fail kind reason =
            Error
                {
                    Problem = Problem.rejected "$" reason
                    Kind = kind
                }

        if obj.ReferenceEquals(bytes, null) || bytes.Length > maximumBytes then
            fail JsonFailureReason.TooLarge "document exceeds its byte limit"
        elif bytes.AsSpan().StartsWith(Encoding.UTF8.Preamble) then
            fail JsonFailureReason.Bom "document starts with a byte order mark"
        else
            try
                UTF8Encoding(false, true).GetCharCount bytes |> ignore

                use document =
                    JsonDocument.Parse(
                        ReadOnlyMemory bytes,
                        JsonDocumentOptions(MaxDepth = maximumDepth)
                    )

                admitRoot document.RootElement
                Ok(ofElement document.RootElement)
            with
            | DuplicateMember ->
                fail
                    JsonFailureReason.DuplicateKey
                    "document violates the integer-only I-JSON profile"
            | ProfileViolation kind -> fail kind "document violates the integer-only I-JSON profile"
            | :? DecoderFallbackException -> fail JsonFailureReason.Encoding "document is not UTF-8"
            | :? JsonException when depthExceeded maximumDepth bytes ->
                fail JsonFailureReason.Depth "document exceeds its nesting limit"
            | :? JsonException -> fail JsonFailureReason.NotJson "document is not one JSON value"
            | :? ArgumentException ->
                fail JsonFailureReason.Schema "document violates the integer-only I-JSON profile"
            | :? InvalidOperationException ->
                fail JsonFailureReason.Unicode "document contains malformed Unicode"

    let readClassifiedWithDepth maximumDepth maximumBytes =
        readProfile maximumDepth maximumBytes ignore

    let readClassified = readClassifiedWithDepth MaximumDepth

    let readWithDepth maximumDepth maximumBytes bytes =
        readClassifiedWithDepth maximumDepth maximumBytes bytes
        |> Result.mapError _.Problem

    /// Check a wrapped member against its own byte allocation before interpreting the envelope.
    let readEnvelope maximumDepth maximumBytes (memberName: string) maximumMemberBytes bytes =
        let admitMember (root: JsonElement) =
            if root.ValueKind = JsonValueKind.Object then
                match root.TryGetProperty memberName with
                | true, memberValue when
                    Encoding.UTF8.GetByteCount(memberValue.GetRawText()) > maximumMemberBytes
                    ->
                    reject JsonFailureReason.Schema
                | _ -> ()

        readProfile maximumDepth maximumBytes admitMember bytes
        |> Result.mapError _.Problem

    let read maximumBytes bytes =
        readClassified maximumBytes bytes |> Result.mapError _.Problem
