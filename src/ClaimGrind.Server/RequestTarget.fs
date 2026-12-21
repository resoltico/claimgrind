namespace ClaimGrind.Server

open System
open Microsoft.AspNetCore.Http
open Microsoft.AspNetCore.Http.Features

/// The request target as the client sent it. The host also offers a decoded and normalized path,
/// under which different targets look alike, so what one hop checks must be what the next receives.
module internal RequestTarget =
    /// The target's bytes as sent; the test server states none, and there the path is as sent.
    let raw (context: HttpContext) =
        match
            context.Features.Get<IHttpRequestFeature>()
            |> Option.ofObj
            |> Option.map _.RawTarget
        with
        | Some target when target.Length > 0 -> target
        | _ -> string context.Request.Path.Value + string context.Request.QueryString.Value

    /// Whether decoding and normalizing the path changed nothing. No route needs an escape, a dot
    /// segment or an absolute target, so a path that needs them names no route.
    let canonical (context: HttpContext) =
        let target = raw context
        let query = target.IndexOf '?'
        let path = if query < 0 then target else target.Substring(0, query)

        path.StartsWith('/')
        && String.Equals(path, context.Request.Path.Value, StringComparison.Ordinal)

    /// The client's method and target when an HTTP/1.1 request line can carry both unchanged.
    /// The host admits control characters, and over HTTP/2 a space, which would split that line;
    /// the HTTP client corrects the case of a known method, which is another method.
    let relayable (context: HttpContext) =
        let target = raw context

        let visible (value: char) =
            value > ' ' && value <= '~' && value <> '#'

        if
            target.StartsWith('/')
            && target |> Seq.forall visible
            && not (context.Request.Method |> Seq.exists Char.IsAsciiLetterLower)
        then
            Some target
        else
            None
