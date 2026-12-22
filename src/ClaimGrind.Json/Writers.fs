namespace ClaimGrind.Json

open System
open System.Globalization
open System.Buffers
open System.Collections.Generic

module internal JsonWriting =
    let private ascii (output: IBufferWriter<byte>) (text: string) =
        let span = output.GetSpan text.Length

        for index in 0 .. text.Length - 1 do
            span[index] <- byte text[index]

        output.Advance text.Length

    let private single (output: IBufferWriter<byte>) (value: byte) =
        output.GetSpan(1)[0] <- value
        output.Advance 1

    let private appendString (output: IBufferWriter<byte>) (value: string) =
        if not (JsonValue.isText value) then
            invalidArg (nameof value) "I-JSON strings require valid Unicode without noncharacters."

        single output (byte '"')

        for rune in value.EnumerateRunes() do
            match rune.Value with
            | 0x22 -> ascii output "\\\""
            | 0x5C -> ascii output "\\\\"
            | 0x08 -> ascii output "\\b"
            | 0x09 -> ascii output "\\t"
            | 0x0A -> ascii output "\\n"
            | 0x0C -> ascii output "\\f"
            | 0x0D -> ascii output "\\r"
            | scalar when scalar < 0x20 ->
                ascii output ("\\u" + scalar.ToString("x4", CultureInfo.InvariantCulture))
            | _ -> output.Advance(rune.EncodeToUtf8(output.GetSpan 4))

        single output (byte '"')

    let private integer (output: IBufferWriter<byte>) (number: int64) =
        let span = output.GetSpan 20
        let mutable written = 0

        if
            not (
                number.TryFormat(
                    span,
                    &written,
                    ReadOnlySpan<char>.Empty,
                    CultureInfo.InvariantCulture
                )
            )
        then
            invalidOp "A safe integer fits in twenty bytes."

        output.Advance written

    let private newline indented depth (output: IBufferWriter<byte>) =
        if indented then
            single output (byte '\n')
            let span = output.GetSpan(depth * 2)
            span.Slice(0, depth * 2).Fill(byte ' ')
            output.Advance(depth * 2)

    let private items indented depth (output: IBufferWriter<byte>) write values =
        values
        |> List.iteri (fun index value ->
            if index > 0 then
                single output (byte ',')

            newline indented (depth + 1) output
            write value)

        if not (List.isEmpty values) then
            newline indented depth output

    let private distinct (members: (string * JsonValue) list) =
        match members with
        | []
        | [ _ ] -> true
        | members ->
            let names = HashSet<string>(StringComparer.Ordinal)
            members |> List.forall (fun (name, _) -> names.Add name)

    let rec private write order indented depth (output: IBufferWriter<byte>) value =
        match value with
        | JsonValue.String text -> appendString output text
        | JsonValue.Integer number ->
            if number < -JsonValue.MaximumInteger || number > JsonValue.MaximumInteger then
                invalidArg (nameof value) "Only safe integers are admitted."

            integer output number
        | JsonValue.Boolean flag -> ascii output (if flag then "true" else "false")
        | JsonValue.Null -> ascii output "null"
        | JsonValue.Array values ->
            single output (byte '[')
            items indented depth output (write order indented (depth + 1) output) values
            single output (byte ']')
        | JsonValue.Object members ->
            if not (distinct members) then
                invalidArg (nameof value) "Duplicate object members are not I-JSON."

            single output (byte '{')
            items indented depth output (writeMember order indented depth output) (order members)
            single output (byte '}')

    and private writeMember order indented depth output (name, value) =
        appendString output name
        ascii output (if indented then ": " else ":")
        write order indented (depth + 1) output value

    /// Writes the UTF-8 encoding of the value, with no byte order mark.
    let writeTo order indented (output: IBufferWriter<byte>) value =
        write order indented 0 output value

    let bytes order indented value =
        let output = ArrayBufferWriter<byte>()
        writeTo order indented output value
        output.WrittenSpan.ToArray()

module CanonicalWriter =
    let private order =
        List.sortWith (fun (a: string, _) (b, _) -> String.CompareOrdinal(a, b))

    let bytes value = JsonWriting.bytes order false value

    /// Appends the canonical UTF-8 encoding, so a caller can hash or compare it without a copy.
    let writeTo (output: IBufferWriter<byte>) value =
        JsonWriting.writeTo order false output value

module WireWriter =
    let bytes value = JsonWriting.bytes id false value
    let indentedBytes value = JsonWriting.bytes id true value
