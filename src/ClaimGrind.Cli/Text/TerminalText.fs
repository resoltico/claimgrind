namespace ClaimGrind.Cli

open System
open System.Globalization
open System.Text

/// Human data is escaped independently of trusted terminal layout and machine serialization.
module internal TerminalText =
    let private unsafeCharacter (character: char) =
        let point = int character
        let category = CharUnicodeInfo.GetUnicodeCategory character

        category = UnicodeCategory.Control
        || category = UnicodeCategory.LineSeparator
        || category = UnicodeCategory.ParagraphSeparator
        || point = 0x061C
        || point = 0x200E
        || point = 0x200F
        || (point >= 0x202A && point <= 0x202E)
        || (point >= 0x2066 && point <= 0x206F)

    /// Backslashes are doubled so a literal escape-like value remains distinguishable.
    let data (value: string) =
        let output = StringBuilder(value.Length)

        for character in value do
            if character = '\\' then
                output.Append("\\\\") |> ignore
            elif unsafeCharacter character then
                output
                    .Append("\\u{")
                    .Append((int character).ToString("X4", CultureInfo.InvariantCulture))
                    .Append('}')
                |> ignore
            else
                output.Append character |> ignore

        output.ToString()

    /// LF belongs to trusted paragraph layout; every retained data segment is independently escaped.
    let paragraphs (value: string) =
        value.Split('\n') |> Array.map data |> String.concat "\n"

    /// Keep a rendered paragraph in one record without re-escaping its existing data escapes.
    let oneLine (value: string) =
        value.Replace("\n", "\\u{000A}", StringComparison.Ordinal)

/// Measure the exact escaped text written to a terminal.
module internal TerminalCells =
    let atoms (text: string) =
        let rec collect index values =
            if index >= text.Length then
                List.rev values
            else
                let size =
                    if text[index] = '\\' && index + 1 < text.Length && text[index + 1] = '\\' then
                        2
                    elif
                        text[index] = '\\'
                        && text.Substring(index).StartsWith("\\u{", StringComparison.Ordinal)
                    then
                        let finish = text.IndexOf('}', index + 3)
                        if finish >= 0 then finish - index + 1 else 1
                    else
                        StringInfo.GetNextTextElement(text, index).Length

                let atom = text.Substring(index, size)
                collect (index + size) (atom :: values)

        collect 0 []

    let atomWidth (atom: string) =
        if atom.StartsWith("\\", StringComparison.Ordinal) then
            atom.Length
        else
            let cells = Wcwidth.UnicodeCalculator.GetWidth(atom)

            if cells < 0 then
                invalidOp "Terminal data must be escaped before table layout."

            cells

    let width text = atoms text |> List.sumBy atomWidth

    /// Continuation lines of a value start at its value column; blank lines stay empty (X5).
    let hang column (value: string) =
        let indent = String(' ', column)

        value.Split '\n'
        |> Array.mapi (fun index line -> if index = 0 || line = "" then line else indent + line)
        |> String.concat "\n"
