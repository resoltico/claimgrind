/// Seeded requests for the relay fuzzer: valid ones, near-valid ones and framing that parsers read
/// differently. Every case is bytes on the wire, because a client library would repair them.
module ClaimGrind.RelayFuzz.Generators

open System
open System.IO
open System.Text

let private ascii (text: string) = Encoding.Latin1.GetBytes text
let private pick (random: Random) (values: 'a array) = values[random.Next values.Length]

let private segments =
    [|
        "api"
        "api"
        "api"
        "echo"
        "health"
        "ready"
        "live"
        "."
        ".."
        "..."
        ""
        "%2e"
        "%2e%2e"
        "%252e%252e"
        ".%2e"
        "%2f"
        "%252f"
        "%5c"
        "\\"
        "a%00b"
        "%"
        "%zz"
        "%c0%ae"
        "%C3%A9"
        "a;b"
        "a:b"
        "a@b"
        "~"
        "%7e"
        "a+b"
        "*"
    |]

let private queries =
    [|
        ""
        ""
        ""
        "?"
        "?x=1"
        "?x=%2e%2e"
        "?x=%252e"
        "?a?b"
        "?x=/../y"
        "?q=%0d%0aX:y"
        "?x=a&x=b"
    |]

/// A request target: often a plain route, otherwise segments that normalize differently.
let private target (random: Random) =
    let path =
        match random.Next 10 with
        | 0
        | 1
        | 2
        | 3 -> "/api/echo"
        | 4 -> "/api/%252e%252e/health/ready"
        | 5 ->
            pick
                random
                [|
                    "http://other.example/api/echo"
                    "//api/echo"
                    "/api/echo#f"
                    "*"
                    "/api//echo"
                    "/API/echo"
                |]
        | _ ->
            "/"
            + String.Join('/', Array.init (1 + random.Next 5) (fun _ -> pick random segments))

    let path =
        if random.Next 25 = 0 then
            path.Insert(random.Next path.Length, string (char (random.Next(1, 256))))
        else
            path

    let query = pick random queries

    if random.Next 25 = 0 then
        let inserted =
            pick
                random
                [|
                    " "
                    " HTTP/1.1\r\nInjected: "
                    "\r\n"
                    "\n"
                    "\t"
                    "\000"
                    "#"
                    "\u00e9"
                    "\127"
                |]

        path + "?x=" + inserted + "y"
    else
        path + query

let private extraHeaders =
    [|
        "ClaimGrind-Forwarded-Client", "203.0.113.9"
        "claimgrind-forwarded-request", "00000000-0000-0000-0000-000000000000"
        "CLAIMGRIND-EDGE-Token", "synthetic"
        "X-Forwarded-For", "203.0.113.9"
        "Cookie", "a=b"
        "ClaimGrind-Contract", "synthetic"
        "ClaimGrind-Contract", "second"
        "Expect", "100-continue"
        "Connection", "ClaimGrind-Contract"
        "Connection", "keep-alive, Upgrade"
        "Upgrade", "h2c"
        "TE", "trailers"
        "Trailer", "ClaimGrind-Contract"
        "Content-Type", "application/json"
        "Accept", "\u00e9"
        "Origin", ""
    |]

let private bodyBytes (random: Random) =
    let bytes = Array.zeroCreate<byte>(pick random [| 0; 1; 7; 200; 5000; 70000 |])
    random.NextBytes bytes

    // Some bodies look like a request, which a framing mistake would execute.
    if random.Next 3 = 0 then
        Array.append (ascii "GET /api/smuggled HTTP/1.1\r\nHost: x\r\n\r\n") bytes
    else
        bytes

let private chunked (random: Random) (body: byte array) (valid: bool) =
    use output = new MemoryStream()
    let write (text: string) = output.Write(ReadOnlySpan(ascii text))
    let mutable offset = 0

    while offset < body.Length do
        let size = min (body.Length - offset) (1 + random.Next 9000)
        let extension = if random.Next 6 = 0 then ";x=\"y\"" else ""
        let prefix = if random.Next 8 = 0 then "000" else ""
        write $"{prefix}{size:X}{extension}\r\n"
        output.Write(body, offset, size)
        write "\r\n"
        offset <- offset + size

    if valid then
        write (
            if random.Next 5 = 0 then
                "0\r\nClaimGrind-Contract: trailer\r\n\r\n"
            else
                "0\r\n\r\n"
        )
    else
        write (
            pick
                random
                [|
                    ""
                    "0\r\n"
                    "-1\r\n\r\n"
                    "FFFFFFFFFFFFFFFFF\r\n"
                    "0x5\r\nhello\r\n0\r\n\r\n"
                    "5\nhello\n0\n\n"
                    " 0\r\n\r\n"
                |]
        )

    output.ToArray()

/// One HTTP/1.1 connection's bytes.
let http1 (random: Random) =
    let method =
        pick
            random
            [|
                "GET"
                "GET"
                "POST"
                "POST"
                "POST"
                "PUT"
                "HEAD"
                "OPTIONS"
                "get"
                "TRACE"
            |]

    let head = StringBuilder()

    let version =
        if random.Next 20 = 0 then
            pick random [| "HTTP/1.0"; "HTTP/1.2"; "HTTP/2.0" |]
        else
            "HTTP/1.1"

    let line ending =
        pick random [| "\r\n"; "\r\n"; "\r\n"; "\r\n"; "\r\n"; "\r\n"; "\r\n"; ending |]

    head.Append(
        $"{method} {target random} {version}\r\nHost: front.example\r\nConnection: close\r\n"
    )
    |> ignore

    for _ in 1 .. random.Next 5 do
        let name, value = pick random extraHeaders
        let separator = if random.Next 25 = 0 then " : " else ": "
        head.Append(name).Append(separator).Append(value).Append(line "\n") |> ignore

    if random.Next 30 = 0 then
        head.Append(" folded\r\n") |> ignore

    let body =
        if method = "GET" && random.Next 4 > 0 then
            [||]
        else
            bodyBytes random

    let framed =
        match random.Next 12 with
        | 0
        | 1
        | 2
        | 3 ->
            head.Append($"Content-Length: {body.Length}\r\n") |> ignore
            body
        | 4
        | 5
        | 6
        | 7 ->
            head.Append("Transfer-Encoding: chunked\r\n") |> ignore
            chunked random body true
        | 8 ->
            head.Append("Transfer-Encoding: chunked\r\n") |> ignore
            chunked random body false
        | 9 ->
            // Both framings, in either order.
            let length = pick random [| "0"; "4"; string body.Length |]

            head.Append(
                if random.Next 2 = 0 then
                    $"Content-Length: {length}\r\nTransfer-Encoding: chunked\r\n"
                else
                    $"Transfer-Encoding: chunked\r\nContent-Length: {length}\r\n"
            )
            |> ignore

            chunked random body true
        | 10 ->
            head.Append(
                pick
                    random
                    [|
                        $"Content-Length: {body.Length}\r\nContent-Length: 0\r\n"
                        $"Content-Length: +{body.Length}\r\n"
                        $"Content-Length: {body.Length}, {body.Length}\r\n"
                        "Content-Length: -1\r\n"
                        "Transfer-Encoding: xchunked\r\n"
                        "Transfer-Encoding: chunked, identity\r\n"
                        "Transfer-Encoding : chunked\r\n"
                        "Transfer-Encoding: gzip, chunked\r\n"
                    |]
            )
            |> ignore

            body
        | _ ->
            head.Append($"Content-Length: {body.Length + 1 + random.Next 50}\r\n") |> ignore
            body

    Array.append (ascii (head.Append("\r\n").ToString())) framed

// HTTP/2 frames, with header blocks as literals without indexing or Huffman coding (RFC 7541).
let private integer (prefixBits: int) (first: byte) (value: int) =
    let limit = (1 <<< prefixBits) - 1

    if value < limit then
        [| first ||| byte value |]
    else
        let bytes = Collections.Generic.List<byte>([ first ||| byte limit ])
        let mutable rest = value - limit

        while rest >= 128 do
            bytes.Add(byte (rest % 128 + 128))
            rest <- rest / 128

        bytes.Add(byte rest)
        bytes.ToArray()

let private literal (name: string, value: string) =
    let name, value = ascii name, ascii value

    Array.concat
        [
            [| 0uy |]
            integer 7 0uy name.Length
            name
            integer 7 0uy value.Length
            value
        ]

let private frame (kind: byte) (flags: byte) (stream: int) (payload: byte array) =
    Array.concat
        [
            [|
                byte (payload.Length >>> 16)
                byte (payload.Length >>> 8)
                byte payload.Length
                kind
                flags
            |]
            [|
                byte (stream >>> 24)
                byte (stream >>> 16)
                byte (stream >>> 8)
                byte stream
            |]
            payload
        ]

/// One HTTP/2 connection's bytes: the preface, one request on stream 1 and the client's farewell.
let http2 (random: Random) =
    let method = pick random [| "GET"; "POST"; "POST"; "POST"; "PUT" |]
    // The initial connection window; a client library would wait for more.
    let body =
        (if method = "GET" && random.Next 4 > 0 then
             [||]
         else
             bodyBytes random)
        |> Array.truncate 65000

    let headers = Collections.Generic.List<string * string>()

    headers.AddRange
        [
            ":method", method
            ":scheme", "http"
            ":path", target random
            ":authority", "front.example"
        ]

    match random.Next 30 with
    | 0 -> headers.Add(":path", "/api/second")
    | 1 -> headers.RemoveAt 2
    | 2 -> headers.Add("transfer-encoding", "chunked")
    | 3 -> headers.Add("connection", "close")
    | 4 -> headers.Add("claimgrind-contract", "a\r\nInjected: b")
    | 5 -> headers.Add("UPPER", "case")
    | _ -> ()

    for _ in 1 .. random.Next 4 do
        let name, value = pick random extraHeaders

        if name <> "Connection" && name <> "Upgrade" then
            headers.Add(name.ToLowerInvariant(), value)

    match random.Next 6 with
    | 0 -> headers.Add("content-length", string body.Length)
    | 1 -> headers.Add("content-length", string (body.Length + 1 + random.Next 9))
    | _ -> ()

    use output = new MemoryStream()
    let write (bytes: byte array) = output.Write(ReadOnlySpan bytes)
    write (ascii "PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n")
    write (frame 4uy 0uy 0 [||])
    let block = headers |> Seq.map literal |> Array.concat
    let ends = if body.Length = 0 && random.Next 2 = 0 then 1uy else 0uy

    if random.Next 4 = 0 then
        let split = random.Next block.Length
        write (frame 1uy ends 1 block[.. split - 1])
        write (frame 9uy 4uy 1 block[split..])
    else
        write (frame 1uy (ends ||| 4uy) 1 block)

    if ends = 0uy then
        let mutable offset = 0

        while offset < body.Length do
            let size = min (body.Length - offset) (1 + random.Next 16000)
            let chunk = body[offset .. offset + size - 1]
            offset <- offset + size

            if random.Next 5 = 0 && size < 16000 then
                let padding = random.Next 100

                write (
                    frame
                        0uy
                        8uy
                        1
                        (Array.concat [ [| byte padding |]; chunk; Array.zeroCreate padding ])
                )
            else
                write (frame 0uy 0uy 1 chunk)

        match random.Next 12 with
        | 0 -> write (frame 3uy 0uy 1 [| 0uy; 0uy; 0uy; 8uy |])
        | 1 -> write (frame 1uy 5uy 1 (literal ("claimgrind-contract", "trailer")))
        | _ -> write (frame 0uy 1uy 1 [||])

    // GOAWAY lets the server close once it has answered.
    write (frame 7uy 0uy 0 (Array.zeroCreate 8))
    output.ToArray()
