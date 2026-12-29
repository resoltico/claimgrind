namespace ClaimGrind.Cli

open System

/// The ID token of a sign-in that approves one request. Only the writer decides whether it does.
type internal ApprovalToken private (value: string) =
    member _.Value = value
    override _.ToString() = "<redacted approval token>"

    static member Admit(value: string | null) =
        match value with
        | null -> Error AccessFailure.OidcResponseInvalid
        | value when
            value.Length > 0
            && value.Length <= 8192
            && (value |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || "-_.".Contains c))
            ->
            Ok(ApprovalToken value)
        | _ -> Error AccessFailure.OidcResponseInvalid
