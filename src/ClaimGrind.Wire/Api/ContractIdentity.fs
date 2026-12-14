namespace ClaimGrind.Wire

open ClaimGrind.Domain
open ClaimGrind.Application.Contracts
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json

open System
open System.Security.Cryptography

module ContractIdentity =
    let private identity =
        lazy
            (OpenApi.document
             |> CanonicalWriter.bytes
             |> SHA256.HashData
             |> Convert.ToHexStringLower)

    let value = identity.Value
