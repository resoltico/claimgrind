namespace ClaimGrind.Cli

open System
open System.Globalization
open System.IO
open Meziantou.Framework

module internal TerminalUnicode =
    [<Flags>]
    type Property =
        | None = 0
        | Space = 1
        | BreakAfter = 2
        | Opening = 4
        | NonStarter = 8
        | Glue = 16
        | RightToLeft = 32
        | Hyphen = 64
        | KatakanaRun = 128

    let private ranges =
        use stream =
            typeof<Property>
                .Assembly.GetManifestResourceStream("ClaimGrind.Cli.UnicodeProperties.tsv")
            |> nonNull

        use reader = new StreamReader(stream)

        let parseHex (text: string) =
            Int32.Parse(text, NumberStyles.HexNumber, CultureInfo.InvariantCulture)

        [|
            while not reader.EndOfStream do
                let line = reader.ReadLine() |> nonNull

                if not (line.StartsWith '#') then
                    let fields = line.Split '\t'
                    let flags = Int32.Parse(fields[2], CultureInfo.InvariantCulture)
                    yield struct (parseHex fields[0], parseHex fields[1], enum<Property> flags)
        |]

    let properties scalar =
        let rec find first last =
            if first > last then
                Property.None
            else
                let index = first + (last - first) / 2
                let struct (lower, upper, flags) = ranges[index]

                if scalar < lower then find first (index - 1)
                elif scalar > upper then find (index + 1) last
                else flags

        find 0 (ranges.Length - 1)

    let hasRightToLeft (text: string) =
        text.EnumerateRunes()
        |> Seq.exists (fun rune -> properties rune.Value &&& Property.RightToLeft <> Property.None)

module internal TerminalLineBreak =
    open TerminalUnicode

    [<RequireQualifiedAccess>]
    type Mode =
        | Caption
        | Name
        | FreeText

    type Unit =
        {
            Before: string
            Text: string
            Cells: int
            Fallback: Unit list
        }

    let unit before text =
        {
            Before = before
            Text = text
            Cells = TerminalCells.width text
            Fallback = []
        }

    let minimum unit =
        match unit.Fallback with
        | [] -> unit.Cells
        | parts -> parts |> List.map _.Cells |> List.max

    type private Atom =
        {
            Text: string
            Start: int
            Scalar: int
            Properties: Property
        }

    let private isEastAsianScalar (scalar: int) =
        match UnicodeScripts.GetScript scalar with
        | UnicodeScript.Han
        | UnicodeScript.Hiragana
        | UnicodeScript.Katakana -> true
        | _ -> false

    let private isEastAsian atom = isEastAsianScalar atom.Scalar

    /// Whether a wrapped line ends and the next begins with Han or kana graphemes.
    let splitsEastAsian (before: string) (after: string) =
        before <> ""
        && after <> ""
        && isEastAsianScalar (Char.ConvertToUtf32(List.last (TerminalCells.atoms before), 0))
        && isEastAsianScalar (Char.ConvertToUtf32(after, 0))

    // A maximal katakana run, including U+30FB and U+30FC, is one loanword.
    let private withinKatakanaRun left right =
        left.Properties.HasFlag Property.KatakanaRun
        && right.Properties.HasFlag Property.KatakanaRun

    let private permitsBoundary left right =
        not (
            left.Properties.HasFlag Property.Opening
            || left.Properties.HasFlag Property.Glue
            || right.Properties.HasFlag Property.NonStarter
            || right.Properties.HasFlag Property.Glue
        )

    let units mode text =
        let mutable offset = 0

        let atoms =
            TerminalCells.atoms text
            |> List.map (fun value ->
                let start = offset
                offset <- start + value.Length
                // Give each display escape an alphabetic class, so its ASCII punctuation
                // cannot introduce a break in the text around it.
                let scalar =
                    if value.StartsWith '\\' then
                        int 'A'
                    else
                        Char.ConvertToUtf32(value, 0)

                {
                    Text = value
                    Start = start
                    Scalar = scalar
                    Properties = properties scalar
                })
            |> List.toArray

        let analysisText =
            atoms
            |> Seq.map (fun atom ->
                if atom.Text.StartsWith '\\' then
                    String('A', atom.Text.Length)
                else
                    atom.Text)
            |> String.Concat

        let opportunities = Collections.Generic.HashSet<int>()

        let mutable breaks =
            Unicode.EnumerateLineBreaks(
                analysisText.AsSpan(),
                UnicodeLineBreakStrictness.Strict,
                UnicodeWordBreakBehavior.Normal
            )

        while breaks.MoveNext() do
            opportunities.Add breaks.Current.Index |> ignore

        let whitespace atom =
            atom.Properties.HasFlag Property.Space
            || (atom.Properties.HasFlag Property.BreakAfter && Char.IsWhiteSpace(atom.Text, 0))

        let preferred left right =
            opportunities.Contains right.Start
            && permitsBoundary left right
            && (whitespace left
                || left.Properties.HasFlag Property.Hyphen
                || (mode <> Mode.Name
                    && not (withinKatakanaRun left right)
                    && (left.Properties.HasFlag Property.BreakAfter
                        || isEastAsian left
                        || isEastAsian right)))

        let slice first finish =
            let start = atoms[first].Start

            let endOffset =
                if finish = atoms.Length then
                    text.Length
                else
                    atoms[finish].Start

            text.Substring(start, endOffset - start)

        let split first finish before =
            let part = unit before (slice first finish)

            if mode = Mode.Caption || part.Cells <= 24 then
                part
            else
                // Keep the entire token when it fits. Use graphemes only when existing
                // opportunities leave a token wider than the column.
                let parts =
                    [
                        let mutable start = first

                        for index in first + 1 .. finish - 1 do
                            if permitsBoundary atoms[index - 1] atoms[index] then
                                yield unit "" (slice start index)
                                start <- index

                        yield unit "" (slice start finish)
                    ]

                { part with Fallback = parts }

        [
            if atoms.Length > 0 then
                let mutable start = 0
                let mutable before = ""

                for index in 1 .. atoms.Length - 1 do
                    if preferred atoms[index - 1] atoms[index] then
                        let mutable finish = index

                        while finish > start && whitespace atoms[finish - 1] do
                            finish <- finish - 1

                        if finish > start then
                            yield split start finish before
                            before <- if finish = index then "" else slice finish index
                            start <- index

                yield split start atoms.Length before
        ]
