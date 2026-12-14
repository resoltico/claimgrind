namespace ClaimGrind.Wire

open System.Text.RegularExpressions
open ClaimGrind.Json

module Limits =
    [<Literal>]
    let MaximumRequestBytes = 65536

    [<Literal>]
    let MaximumResponseBytes = 4194304

module HttpJson =
    let mediaType = "application/json"

    // Singleton grammar for the one supported optional parameter. The final
    // negative lookahead anchors the match even before a trailing newline.
    let mediaPattern =
        """^(?![\s\S]*[^\x00-\x7f])[ \t]*application/json[ \t]*(?:;[ \t]*charset[ \t]*=[ \t]*(?:utf-8|"utf-8")[ \t]*)?(?![\s\S])"""

    let private media =
        Regex(mediaPattern, RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

    let acceptsMedia =
        function
        | [ value: string ] -> media.IsMatch value
        | _ -> false

    let profile =
        JsonValue.Object
            [
                "maximumRequestBytes", JsonValue.Integer(int64 Limits.MaximumRequestBytes)
                "maximumResponseBytes", JsonValue.Integer(int64 Limits.MaximumResponseBytes)
                "maximumDepth", JsonValue.Integer(int64 StrictJson.MaximumDepth)
                "depthCounts", JsonValue.String "objects and arrays, including the root container"
                "maximumSafeInteger", JsonValue.Integer JsonValue.MaximumInteger
                "integerGrammar", JsonValue.String StrictJson.integerGrammar
                "encoding", JsonValue.String "UTF-8"
                "bomAllowed", JsonValue.Boolean false
                "duplicateMembersAllowed", JsonValue.Boolean false
                "unicode",
                JsonValue.String
                    "Unicode scalar values excluding noncharacters, in strings and decoded member names. Escaped U+0000 is admitted."
                "documentsPerBody", JsonValue.Integer 1L
                "mediaTypePattern", JsonValue.String mediaPattern
            ]
