namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Reflection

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
            let sibling = Path.ChangeExtension(assembly, null) |> nonNull

            let apphost =
                if isEntryAssembly then
                    Option.defaultValue sibling processPath
                else
                    sibling

            if File.Exists apphost then
                apphost, []
            else
                "dotnet", [ assembly ]

    let startInfo arguments =
        let assembly = Assembly.GetExecutingAssembly()

        let executable, prefix =
            launchTarget
                (Option.ofObj Environment.ProcessPath)
                assembly.Location
                (obj.ReferenceEquals(assembly, Assembly.GetEntryAssembly()))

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
