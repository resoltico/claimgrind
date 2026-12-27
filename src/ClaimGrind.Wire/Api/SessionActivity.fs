namespace ClaimGrind.Wire

open System
open System.Globalization
open ClaimGrind.Domain
open ClaimGrind.Application.Contracts

/// What a page with a browser session says about the person, and what it learns about the session.
module SessionActivity =
    /// In a request: how many milliseconds ago the person last did something in the page. Only this
    /// keeps a session from its idle end; a request without it says nothing about the person.
    [<Literal>]
    let HeaderName = "ClaimGrind-Activity"

    /// In a reply to a request with a session: which limit ends it, and when.
    [<Literal>]
    let EndHeaderName = "ClaimGrind-Session-End"

    /// Longer ago than any session lasts.
    let maximumAge = TimeSpan.FromDays 1.

    let limits =
        Vocabulary.ofUnion<SessionLimit> "session-limit" TokenCasing.ScreamingSnake None

    /// Anything but one plain whole number within the limit says nothing, and refuses nothing.
    let tryAge (values: string list) =
        match values with
        | [ value ] when value.Length <= 8 && value <> "" && value |> Seq.forall Char.IsAsciiDigit ->
            let age =
                Int64.Parse(value, NumberStyles.None, CultureInfo.InvariantCulture)
                |> float
                |> TimeSpan.FromMilliseconds

            if age <= maximumAge then Some age else None
        | _ -> None

    let private milliseconds (value: TimeSpan) =
        (int64 value.TotalMilliseconds).ToString CultureInfo.InvariantCulture

    let formatEnd (value: SessionEnd) =
        String.Join(
            ";",
            Vocabulary.token limits value.Limit,
            "remaining=" + milliseconds value.Remaining,
            "notice=" + milliseconds value.Notice
        )
