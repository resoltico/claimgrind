module ClaimGrind.Domain.Inputs.AttachmentInputs

open System
open System.Globalization
open ClaimGrind.Domain

[<RequireQualifiedAccess>]
type AttachmentLengthProblem =
    | Invalid
    | TooLarge

let private target = TaskInputId.Target

let private requiredValue violation parse value =
    parse value |> Option.map Ok |> Option.defaultValue (Error violation)

let private limit =
    AttachmentLimits.FileBytes.ToString(CultureInfo.InvariantCulture)

let length (value: string) =
    if
        String.IsNullOrEmpty value
        || (value.Length > 1 && value[0] = '0')
        || not (Seq.forall Char.IsAsciiDigit value)
    then
        Error AttachmentLengthProblem.Invalid
    elif
        value.Length > limit.Length
        || (value.Length = limit.Length && String.CompareOrdinal(value, limit) > 0)
    then
        Error AttachmentLengthProblem.TooLarge
    else
        Ok(Int64.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture))

let declaredLength (inputs: InputMap) =
    match Map.tryFind (target InputTarget.AttachmentLength) inputs.Values with
    | Some(InputValue.Text value) -> length value
    | _ -> Error AttachmentLengthProblem.Invalid

let intent inputs =
    let name =
        Parsing.scalar
            InputTarget.AttachmentName
            (requiredValue Violation.AttachmentNameInvalid AttachmentName.parse)
            inputs

    let count =
        Parsing.scalar
            InputTarget.AttachmentLength
            (length >> Result.mapError (fun _ -> Violation.AttachmentLengthInvalid))
            inputs

    let digest =
        Parsing.scalar
            InputTarget.AttachmentDigest
            (requiredValue Violation.AttachmentDigestInvalid AttachmentDigest.parse)
            inputs

    Admission.map2 (fun name count -> name, count) name count
    |> fun nameAndCount ->
        Admission.map2
            (fun (name, count) digest -> AttachmentIntent.create name count digest |> Option.get)
            nameAndCount
            digest

let admissible inputs =
    intent inputs
    |> Result.bind (fun parsed ->
        if AttachmentType.refused (AttachmentIntent.name parsed) then
            Error(Parsing.issue InputTarget.AttachmentName Violation.AttachmentTypeRefused)
        else
            Ok parsed)

let nameChange (inputs: InputMap) intent =
    match Map.tryFind (target InputTarget.AttachmentName) inputs.Values with
    | Some(InputValue.Text supplied) ->
        AttachmentName.change supplied (AttachmentIntent.name intent)
    | _ -> None

let canonicalInputs (inputs: InputMap) intent =
    let values =
        inputs.Values
        |> Map.add
            (target InputTarget.AttachmentName)
            (InputValue.Text(AttachmentName.value (AttachmentIntent.name intent)))
        |> Map.add
            (target InputTarget.AttachmentLength)
            (InputValue.Text(
                (AttachmentIntent.length intent).ToString(CultureInfo.InvariantCulture)
            ))
        |> Map.add
            (target InputTarget.AttachmentDigest)
            (InputValue.Text(AttachmentDigest.value (AttachmentIntent.digest intent)))

    InputMap.create values (inputs.Collections |> Map.map (fun _ rows -> rows |> List.map _.Values))
    |> Option.get
