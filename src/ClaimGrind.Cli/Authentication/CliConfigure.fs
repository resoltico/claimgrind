namespace ClaimGrind.Cli

open ClaimGrind.CommandLine

open System
open ClaimGrind.Domain
open ClaimGrind.Wire
open ClaimGrind.Presentation
open ClaimGrind.Json

[<RequireQualifiedAccess>]
type ConfigurationInvocation =
    | Show of json: bool
    | Save of Map<CliSetting, string>

[<RequireQualifiedAccess>]
type internal ConfiguredValue =
    | Public of string option
    | SecretFilePresent of bool

type internal ConfigurationReport =
    {
        ProfileFile: string
        EffectiveLanguage: string * string
        EffectiveDisplayLocale: string * string
        Settings: (string * ConfiguredValue * string) list
    }

module internal CliConfigure =
    let private names =
        CliProfile.fields
        |> List.map (fun (setting, name) -> "--" + CommandGrammar.kebab name, setting)
        |> Map.ofList

    let private value flag text =
        Map.tryFind flag names
        |> Option.map (fun setting -> Ok(setting, text))
        |> Option.defaultValue (Error(UsageError.UnknownOption(flag, None)))

    let private collect arguments =
        let rec loop values =
            function
            | [] -> Ok values
            | flag :: text :: tail ->
                value flag text
                |> Result.bind (fun (setting, text) ->
                    if Map.containsKey setting values then
                        Error(UsageError.DuplicateOption flag)
                    else
                        loop (Map.add setting text values) tail)
            | [ flag ] -> Error(UsageError.MissingValue flag)

        loop Map.empty arguments

    let private json (report: ConfigurationReport) =
        let fields =
            report.Settings
            |> List.map (fun (name, value, source) ->
                let settingValue =
                    match value with
                    | ConfiguredValue.SecretFilePresent present ->
                        "present", JsonValue.Boolean present
                    | ConfiguredValue.Public value ->
                        "value",
                        value |> Option.map JsonValue.String |> Option.defaultValue JsonValue.Null

                name, JsonValue.Object [ settingValue; "source", JsonValue.String source ])

        let effective (value, source) =
            JsonValue.Object [ "value", JsonValue.String value; "source", JsonValue.String source ]

        JsonValue.Object
            [
                "profileFile", JsonValue.String report.ProfileFile
                "effectiveLanguage", effective report.EffectiveLanguage
                "effectiveDisplayLocale", effective report.EffectiveDisplayLocale
                "settings", JsonValue.Object fields
            ]
        |> WireWriter.indentedBytes

    let reportWith environment =
        RemoteConfiguration.sources environment
        |> Result.bind (fun (path, values) ->
            let profile =
                values
                |> Map.toList
                |> List.choose (fun (setting, (value, source)) ->
                    if source = "profile" then
                        value |> Option.map (fun value -> setting, value)
                    else
                        None)
                |> Map.ofList

            let language = CliLanguage.choose environment profile

            CliLanguage.displayLocale environment profile (fst language) None
            |> Result.mapError (fun _ -> CliFailure.ConfigurationInvalid)
            |> Result.map (fun (context, source) ->
                {
                    ProfileFile = path
                    EffectiveLanguage = language
                    EffectiveDisplayLocale = context.DisplayLocale, source
                    Settings =
                        InputDiagnostics.settings
                        |> List.map (fun (setting, name) ->
                            let value, source = values[setting]

                            let value =
                                if setting = CliSetting.SecretFile then
                                    ConfiguredValue.SecretFilePresent value.IsSome
                                else
                                    ConfiguredValue.Public value

                            name, value, source)
                }))

    let report () =
        reportWith RemoteConfiguration.environment

    let showWith environment =
        reportWith environment |> Result.map json

    let show () =
        showWith RemoteConfiguration.environment

    let save updates =
        CliProfile.location RemoteConfiguration.environment
        |> Result.bind (fun path ->
            CliProfile.read path
            |> Result.bind (fun existing ->
                let values =
                    Map.fold (fun values key value -> Map.add key value values) existing updates

                RemoteConfiguration.validatePublic values
                |> Result.bind (fun () -> CliProfile.write path values)
                |> Result.map (fun () ->
                    CliLanguage.choose RemoteConfiguration.environment values |> fst)))

    let admit arguments =
        match arguments with
        | [] -> Error(UsageError.MissingOption "--service-url")
        | _ -> collect arguments |> Result.map ConfigurationInvocation.Save
