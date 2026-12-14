namespace ClaimGrind.ContractGeneration

open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation

open ClaimGrind.Json

module ContractArtifacts =
    let all () =
        let catalogs = CatalogValidation.validate ()

        [
            {
                Name = "codes.ts"
                Bytes =
                    System.Text.Encoding.UTF8.GetBytes(
                        "// Generated from Core's authored supported-code snapshots.\nexport const codeVocabularies = "
                        + System.Text.Json.JsonSerializer.Serialize(
                            {|
                                country =
                                    {|
                                        codes = CodeVocabularies.countries
                                        asOf = CodeVocabularies.countryAsOf
                                        source = CodeVocabularies.countrySource
                                    |}
                                currency =
                                    {|
                                        codes = CodeVocabularies.currencies
                                        asOf = CodeVocabularies.currencyAsOf
                                        source = CodeVocabularies.currencySource
                                    |}
                            |}
                        )
                        + " as const;\n"
                    )
            }
            {
                Name = "legal.ts"
                Bytes =
                    System.Text.Encoding.UTF8.GetBytes(
                        "// Generated from Core legal metadata.\nexport const legal = "
                        + System.Text.Json.JsonSerializer.Serialize(
                            {|
                                copyright = LegalNotice.copyright
                                rights = LegalNotice.rights
                                productName = LegalNotice.productName
                                licenseName = LegalNotice.licenseName
                                license = LegalNotice.license
                                licenseFile = LegalNotice.licenseFile
                                sourceFile = LegalNotice.sourceFile
                                projectNotice = LegalNotice.projectNotice
                                commercialNotice = LegalNotice.commercialNotice
                                thirdPartyNotices = LegalNotice.thirdPartyNotices
                            |}
                        )
                        + " as const;\n"
                    )
            }
            {
                Name = "openapi.json"
                Bytes = Array.append (WireWriter.indentedBytes OpenApi.document) [| byte '\n' |]
            }
            {
                Name = "client.ts"
                Bytes = TypeScript.source ContractIdentity.value
            }
            {
                Name = "messages.ts"
                Bytes = MessageGeneration.source catalogs
            }
            {
                Name = "catalog.json"
                Bytes = ContractDocuments.catalog ()
            }
        ]
