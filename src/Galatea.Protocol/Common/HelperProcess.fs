namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Reflection
open System.Runtime.Loader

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

    let hostedAppPath (assemblies: Assembly seq) (helperLocation: string) baseDirectory =
        assemblies
        |> Seq.tryFind (fun assembly ->
            not assembly.IsDynamic
            && assembly.GetName().Name = "Galatea.App"
            && assembly.Location <> "")
        |> Option.map _.Location
        |> Option.defaultWith (fun () ->
            let directory =
                if helperLocation = "" then
                    baseDirectory
                else
                    Path.GetDirectoryName helperLocation |> nonNull

            Path.Combine(directory, "Galatea.App.dll"))

    let startInfo arguments =
        let assembly, isApp =
            match Assembly.GetEntryAssembly() |> Option.ofObj with
            | Some entry when entry.GetName().Name = "Galatea.App" -> entry.Location, true
            | _ ->
                let helper = Assembly.GetExecutingAssembly()
                let context = AssemblyLoadContext.GetLoadContext helper |> nonNull
                hostedAppPath context.Assemblies helper.Location AppContext.BaseDirectory, false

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
