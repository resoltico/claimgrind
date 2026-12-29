namespace ClaimGrind.CommandLine



open System
open System.Globalization
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type CollectionProblem =
    | MalformedJson
    | DuplicateMember
    | ExpectedObject
    | UnknownMember
    | InvalidMember
    | TooLarge

[<RequireQualifiedAccess>]
type UsageError =
    | UnknownCommand of command: string * suggestions: string list
    | UnknownOption of flag: string * suggestion: string option
    | SettingRequired
    | MissingOption of flag: string
    | MissingOperand of operand: string
    | ExtraOperand of operand: string
    | InvalidValue of flag: string * value: string
    | InvalidValueWithReason of flag: string * value: string * reason: string
    | InvalidInteger of flag: string * value: string
    | InvalidRange of flag: string * value: string * minimum: int64 * maximum: int64
    | InvalidUuid of flag: string * value: string
    | InvalidBoolean of flag: string * value: string
    | InvalidCollection of flag: string * problem: CollectionProblem
    | InvalidCollectionCount of flag: string * minimum: int * maximum: int
    | InvalidChoice of flag: string * value: string * allowed: string list
    | NotApplicable of flag: string * because: string
    | DuplicateOption of flag: string
    | MissingValue of flag: string
    | RequestTooLarge of maximumBytes: int
    | AttachmentFileTooLarge of maximumBytes: int * actualBytes: int64
    | UnknownTopic of topic: string
    | UnknownSchema of schema: string
    | ConfirmationRequired of value: string

module UsageError =
    open Codec

    let private selections =
        [
            variant
                "UNKNOWN_COMMAND"
                UsageError.UnknownCommand
                (function
                | UsageError.UnknownCommand(command, suggestions) -> Some(command, suggestions)
                | _ -> None)
                (record (fun command suggestions -> command, suggestions)
                 |> field "command" fst text
                 |> field "suggestions" snd (list Int32.MaxValue text))
            variant
                "UNKNOWN_OPTION"
                UsageError.UnknownOption
                (function
                | UsageError.UnknownOption(flag, suggestion) -> Some(flag, suggestion)
                | _ -> None)
                (record (fun flag suggestion -> flag, suggestion)
                 |> field "flag" fst text
                 |> field "suggestion" snd (nullable text))
            variant
                "SETTING_REQUIRED"
                (fun () -> UsageError.SettingRequired)
                (function
                | UsageError.SettingRequired -> Some()
                | _ -> None)
                (record ())
            variant
                "MISSING_OPTION"
                UsageError.MissingOption
                (function
                | UsageError.MissingOption flag -> Some flag
                | _ -> None)
                (record id |> field "flag" id text)
            variant
                "MISSING_OPERAND"
                UsageError.MissingOperand
                (function
                | UsageError.MissingOperand operand -> Some operand
                | _ -> None)
                (record id |> field "operand" id text)
        ]

    let private values =
        [
            variant
                "EXTRA_OPERAND"
                UsageError.ExtraOperand
                (function
                | UsageError.ExtraOperand operand -> Some operand
                | _ -> None)
                (record id |> field "operand" id text)
            variant
                "INVALID_VALUE"
                UsageError.InvalidValue
                (function
                | UsageError.InvalidValue(flag, value) -> Some(flag, value)
                | _ -> None)
                (record (fun flag value -> flag, value)
                 |> field "flag" fst text
                 |> field "value" snd text)
            variant
                "INVALID_VALUE_WITH_REASON"
                (fun (flag, value, reason) ->
                    UsageError.InvalidValueWithReason(flag, value, reason))
                (function
                | UsageError.InvalidValueWithReason(flag, value, reason) ->
                    Some(flag, value, reason)
                | _ -> None)
                (record (fun flag value reason -> flag, value, reason)
                 |> field "flag" (fun (flag, _, _) -> flag) text
                 |> field "value" (fun (_, value, _) -> value) text
                 |> field "reason" (fun (_, _, reason) -> reason) text)
            variant
                "INVALID_CHOICE"
                UsageError.InvalidChoice
                (function
                | UsageError.InvalidChoice(flag, value, allowed) -> Some(flag, value, allowed)
                | _ -> None)
                (record (fun flag value allowed -> flag, value, allowed)
                 |> field "flag" (fun (flag, _, _) -> flag) text
                 |> field "value" (fun (_, value, _) -> value) text
                 |> field "allowed" (fun (_, _, allowed) -> allowed) (list Int32.MaxValue text))
            variant
                "NOT_APPLICABLE"
                UsageError.NotApplicable
                (function
                | UsageError.NotApplicable(flag, because) -> Some(flag, because)
                | _ -> None)
                (record (fun flag because -> flag, because)
                 |> field "flag" fst text
                 |> field "because" snd text)
        ]

    let private cardinality =
        let byteCount =
            text
            |> interpret
                (fun path value ->
                    match
                        Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture)
                    with
                    | true, bytes when bytes.ToString(CultureInfo.InvariantCulture) = value ->
                        Ok bytes
                    | _ ->
                        Error
                            {
                                Path = path
                                Reason = ProblemReason.Rejected "Invalid byte count."
                            })
                (fun (bytes: int64) -> bytes.ToString(CultureInfo.InvariantCulture))

        [
            variant
                "DUPLICATE_OPTION"
                UsageError.DuplicateOption
                (function
                | UsageError.DuplicateOption flag -> Some flag
                | _ -> None)
                (record id |> field "flag" id text)
            variant
                "MISSING_VALUE"
                UsageError.MissingValue
                (function
                | UsageError.MissingValue flag -> Some flag
                | _ -> None)
                (record id |> field "flag" id text)
            variant
                "REQUEST_TOO_LARGE"
                UsageError.RequestTooLarge
                (function
                | UsageError.RequestTooLarge maximum -> Some maximum
                | _ -> None)
                (record id
                 |> field "maximumBytes" id (integer 0L (int64 Int32.MaxValue) |> map int int64))
            variant
                "ATTACHMENT_FILE_TOO_LARGE"
                UsageError.AttachmentFileTooLarge
                (function
                | UsageError.AttachmentFileTooLarge(maximum, actual) -> Some(maximum, actual)
                | _ -> None)
                (record (fun maximum actual -> maximum, actual)
                 |> field "maximumBytes" fst (integer 0L (int64 Int32.MaxValue) |> map int int64)
                 |> field "actualBytes" snd byteCount)
            variant
                "UNKNOWN_TOPIC"
                UsageError.UnknownTopic
                (function
                | UsageError.UnknownTopic topic -> Some topic
                | _ -> None)
                (record id |> field "topic" id text)
            variant
                "UNKNOWN_SCHEMA"
                UsageError.UnknownSchema
                (function
                | UsageError.UnknownSchema schema -> Some schema
                | _ -> None)
                (record id |> field "schema" id text)
            variant
                "CONFIRMATION_REQUIRED"
                UsageError.ConfirmationRequired
                (function
                | UsageError.ConfirmationRequired value -> Some value
                | _ -> None)
                (record id |> field "value" id text)
        ]

    let private collectionProblem =
        enumeration
            [
                CollectionProblem.MalformedJson, "MALFORMED_JSON"
                CollectionProblem.DuplicateMember, "DUPLICATE_MEMBER"
                CollectionProblem.ExpectedObject, "EXPECTED_OBJECT"
                CollectionProblem.UnknownMember, "UNKNOWN_MEMBER"
                CollectionProblem.InvalidMember, "INVALID_MEMBER"
                CollectionProblem.TooLarge, "TOO_LARGE"
            ]

    let private typedValues =
        [
            variant
                "INVALID_INTEGER"
                UsageError.InvalidInteger
                (function
                | UsageError.InvalidInteger(flag, value) -> Some(flag, value)
                | _ -> None)
                (record (fun flag value -> flag, value)
                 |> field "flag" fst text
                 |> field "value" snd text)
            variant
                "INVALID_UUID"
                UsageError.InvalidUuid
                (function
                | UsageError.InvalidUuid(flag, value) -> Some(flag, value)
                | _ -> None)
                (record (fun flag value -> flag, value)
                 |> field "flag" fst text
                 |> field "value" snd text)
            variant
                "INVALID_BOOLEAN"
                UsageError.InvalidBoolean
                (function
                | UsageError.InvalidBoolean(flag, value) -> Some(flag, value)
                | _ -> None)
                (record (fun flag value -> flag, value)
                 |> field "flag" fst text
                 |> field "value" snd text)
            variant
                "INVALID_COLLECTION"
                UsageError.InvalidCollection
                (function
                | UsageError.InvalidCollection(flag, problem) -> Some(flag, problem)
                | _ -> None)
                (record (fun flag problem -> flag, problem)
                 |> field "flag" fst text
                 |> field "problem" snd collectionProblem)
            variant
                "INVALID_COLLECTION_COUNT"
                UsageError.InvalidCollectionCount
                (function
                | UsageError.InvalidCollectionCount(flag, minimum, maximum) ->
                    Some(flag, minimum, maximum)
                | _ -> None)
                (record (fun flag minimum maximum -> flag, minimum, maximum)
                 |> field "flag" (fun (flag, _, _) -> flag) text
                 |> field
                     "minimum"
                     (fun (_, minimum, _) -> minimum)
                     (integer 0L (int64 Int32.MaxValue) |> map int int64)
                 |> field
                     "maximum"
                     (fun (_, _, maximum) -> maximum)
                     (integer 0L (int64 Int32.MaxValue) |> map int int64))
        ]

    let private ranges =
        [
            variant
                "INVALID_RANGE"
                UsageError.InvalidRange
                (function
                | UsageError.InvalidRange(flag, value, minimum, maximum) ->
                    Some(flag, value, minimum, maximum)
                | _ -> None)
                (record (fun flag value minimum maximum -> flag, value, minimum, maximum)
                 |> field "flag" (fun (flag, _, _, _) -> flag) text
                 |> field "value" (fun (_, value, _, _) -> value) text
                 |> field
                     "minimum"
                     (fun (_, _, minimum, _) -> minimum)
                     (integer -JsonValue.MaximumInteger JsonValue.MaximumInteger)
                 |> field
                     "maximum"
                     (fun (_, _, _, maximum) -> maximum)
                     (integer -JsonValue.MaximumInteger JsonValue.MaximumInteger))
        ]

    let codec =
        tagged "UsageError" (selections @ values @ cardinality @ typedValues @ ranges)
