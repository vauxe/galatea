namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO

module internal HelperProcess =
    let private isDotnetMuxer (path: string) (assembly: string) =
        let directory = Path.GetDirectoryName path |> nonNull

        Directory.Exists(Path.Combine(directory, "host", "fxr"))
        || (String.Equals(Path.GetFileName path, "dotnet", StringComparison.OrdinalIgnoreCase)
            && directory <> (Path.GetDirectoryName assembly |> nonNull))

    let launchTarget (processPath: string option) (assembly: string) isEntryAssembly =
        match processPath with
        | Some path when assembly = "" && isEntryAssembly -> path, []
        | _ when assembly = "" -> invalidOp "Cannot locate a Galatea executable for single-file helper launch."
        | Some path when isDotnetMuxer path assembly -> path, [ assembly ]
        | _ ->
            let sibling = Path.ChangeExtension(assembly, null)

            let apphost =
                if isEntryAssembly then
                    Option.defaultValue sibling processPath
                else
                    sibling

            if File.Exists apphost then
                apphost, []
            else
                "dotnet", [ assembly ]

    let hostedAppPath (paths: string seq) baseDirectory =
        let find name =
            paths |> Seq.tryFind (fun path -> Path.GetFileName path = name)

        find "Galatea.App.dll"
        |> Option.defaultWith (fun () ->
            let directory =
                find "Galatea.Protocol.dll"
                |> Option.map (fun path -> Path.GetDirectoryName path |> nonNull)
                |> Option.defaultValue baseDirectory

            Path.Combine(directory, "Galatea.App.dll"))

    let startInfo arguments =
        let isApp = AppDomain.CurrentDomain.FriendlyName = "Galatea.App"

        let assembly =
            if isApp then
                let dll = Path.Combine(AppContext.BaseDirectory, "Galatea.App.dll")
                if File.Exists dll then dll else ""
            else
                let path =
                    match AppContext.GetData "Galatea.App.Path" with
                    | :? string as path when Path.IsPathFullyQualified path -> path
                    | null ->
                        let paths =
                            match AppContext.GetData "TRUSTED_PLATFORM_ASSEMBLIES" with
                            | :? string as paths -> paths.Split(Path.PathSeparator)
                            | _ -> [||]

                        hostedAppPath paths AppContext.BaseDirectory
                    | _ -> invalidOp "Galatea.App.Path must be an absolute path to Galatea.App.dll."

                if not (File.Exists path) then
                    invalidOp
                        $"Cannot find {path}. Set Galatea.App.Path in AppContext to the absolute Galatea.App.dll path."

                path

        let executable, prefix =
            launchTarget (Option.ofObj Environment.ProcessPath) assembly isApp

        let info =
            ProcessStartInfo(
                executable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        (prefix @ arguments) |> List.iter info.ArgumentList.Add
        info
