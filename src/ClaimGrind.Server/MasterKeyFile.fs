namespace ClaimGrind.Server

open System.Security.Cryptography
open ClaimGrind.Application
open ClaimGrind.HostSecurity

module internal MasterKeyFile =
    let read path =
        match PrivateFile.read MasterKey.Size path with
        | Error _ -> None
        | Ok bytes ->
            try
                MasterKey.admit bytes
            finally
                CryptographicOperations.ZeroMemory bytes

/// The ledger signing key: a PKCS#8 PEM ECDSA P-256 private key in a private file.
module internal LedgerKeyFile =
    [<Literal>]
    let private MaximumBytes = 4096

    let read path =
        match PrivateFile.read MaximumBytes path with
        | Error _ -> None
        | Ok bytes ->
            try
                try
                    LedgerSigningKey.admit (System.Text.Encoding.ASCII.GetString bytes)
                with :? System.ArgumentException ->
                    None
            finally
                CryptographicOperations.ZeroMemory bytes
