namespace ClaimGrind.Server

open System
open System.Text
open System.Security.Cryptography
open ClaimGrind.HostSecurity

module internal PrivateInputs =
    let private decoded (content: Result<byte array, PrivateFileFailure>) =
        match content with
        | Error reason -> Error reason
        | Ok bytes ->
            try
                try
                    Ok(UTF8Encoding(false, true).GetString bytes)
                with :? DecoderFallbackException ->
                    Error PrivateFileFailure.Unreadable
            finally
                CryptographicOperations.ZeroMemory(Span<byte>(bytes))

    let text limit path = PrivateFile.read limit path |> decoded

    let publicText limit path =
        PrivateFile.readPublic limit path |> decoded
