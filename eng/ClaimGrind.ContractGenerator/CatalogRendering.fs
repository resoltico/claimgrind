namespace ClaimGrind.ContractGeneration

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json

module ContractCatalog =
    let renderFrom (document: CatalogDocument) =
        document
        |> CatalogCodecs.codec.Write
        |> WireWriter.indentedBytes
        |> fun bytes -> Array.append bytes [| byte '\n' |]

    let render () = renderFrom Catalog.document
