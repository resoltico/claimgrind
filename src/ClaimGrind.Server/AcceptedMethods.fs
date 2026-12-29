namespace ClaimGrind.Server

open System
open ClaimGrind.Domain

/// What a refused value of the claim `amr` shows instead of something the person holds.
[<RequireQualifiedAccess>]
type MethodShortcoming =
    /// Something the person knows.
    | KnowledgeOnly
    /// That someone is there.
    | PresenceOnly
    /// A place, a risk estimate or a Windows log-on.
    | CircumstanceOnly
    /// A body feature, without the device or key it unlocked.
    | BodyFeatureOnly

module MethodShortcoming =
    let token =
        Vocabulary.token (
            Vocabulary.ofUnion<MethodShortcoming>
                "methodShortcoming"
                TokenCasing.ScreamingSnake
                None
        )

[<RequireQualifiedAccess>]
type MethodListProblem =
    /// Nothing listed, or a blank, overlong or repeated value.
    | Malformed
    /// A value of RFC 8176 that proves no second factor.
    | Insufficient of value: string * MethodShortcoming

/// The values of the claim `amr` (RFC 8176) that this installation accepts as proof of a second
/// factor. One of them in a signed token is enough; values are compared exactly.
type AcceptedMethods = private AcceptedMethods of Set<string>

module AcceptedMethods =
    let private maximumLength = 64

    /// The only list of refused values. `hwk`, `swk`, `sc` and `otp` name what a provider that
    /// states one of these can state instead.
    let internal refused =
        Map.ofList
            [
                "pwd", MethodShortcoming.KnowledgeOnly
                "pin", MethodShortcoming.KnowledgeOnly
                "kba", MethodShortcoming.KnowledgeOnly
                "user", MethodShortcoming.PresenceOnly
                "geo", MethodShortcoming.CircumstanceOnly
                "rba", MethodShortcoming.CircumstanceOnly
                "wia", MethodShortcoming.CircumstanceOnly
                "face", MethodShortcoming.BodyFeatureOnly
                "fpt", MethodShortcoming.BodyFeatureOnly
                "iris", MethodShortcoming.BodyFeatureOnly
                "retina", MethodShortcoming.BodyFeatureOnly
                "vbm", MethodShortcoming.BodyFeatureOnly
            ]

    let parse (text: string) =
        let values = text.Split ',' |> Array.map _.Trim() |> Array.toList

        let insufficient =
            values
            |> List.choose (fun value ->
                let known = value.ToLowerInvariant()

                refused
                |> Map.tryFind known
                |> Option.map (fun shows -> MethodListProblem.Insufficient(known, shows)))
            |> List.distinct

        if
            values |> List.exists (fun value -> value = "" || value.Length > maximumLength)
            || List.distinct values <> values
        then
            Error [ MethodListProblem.Malformed ]
        elif not insufficient.IsEmpty then
            Error insufficient
        else
            Ok(AcceptedMethods(Set.ofList values))

    let provenBy stated (AcceptedMethods accepted) =
        stated |> Seq.exists (fun value -> Set.contains value accepted)

    /// The same text for the same list in any order; no value holds a comma.
    let canonical (AcceptedMethods accepted) = String.Join(',', accepted)
