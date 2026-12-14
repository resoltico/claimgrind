namespace ClaimGrind.Server

open System.Security.Cryptography
open ClaimGrind.Application
open ClaimGrind.HostSecurity

module internal MasterKeyFile =
    [<Literal>]
    let setting = "CLAIMGRIND_DATA_KEY_FILE"

    let read path =
        match PrivateFile.read MasterKey.Size path with
        | Error _ -> None
        | Ok bytes ->
            try
                MasterKey.admit bytes
            finally
                CryptographicOperations.ZeroMemory bytes
