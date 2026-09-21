namespace Galatea.App

open System
open System.IO

module AgentDirectory =
    let internal resolveDefaultPath (isWindows: bool) (isMacOS: bool) home localData (xdgData: string option) =
        let resolved =
            if isWindows then
                Path.Combine(localData, "Galatea")
            elif isMacOS then
                Path.Combine(home, "Library", "Application Support", "Galatea")
            else
                let root =
                    match xdgData with
                    | Some value when Path.IsPathFullyQualified value -> value
                    | _ -> Path.Combine(home, ".local", "share")

                Path.Combine(root, "galatea")

        if not (Path.IsPathFullyQualified resolved) then
            invalidOp "The operating system did not provide an absolute application data directory."

        resolved

    let defaultPath () =
        resolveDefaultPath
            (OperatingSystem.IsWindows())
            (OperatingSystem.IsMacOS())
            (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
            (Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData)
            (Environment.GetEnvironmentVariable "XDG_DATA_HOME" |> Option.ofObj)

    let internal installDefaults path =
        if OperatingSystem.IsWindows() then
            Directory.CreateDirectory path |> ignore
        else
            Directory.CreateDirectory(
                path,
                UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
            )
            |> ignore

        let install name resource =
            let target = Path.Combine(path, name)

            if not (File.Exists target) then
                let temporary = Path.Combine(path, "." + name + "." + Guid.NewGuid().ToString("N"))

                try
                    do
                        use source =
                            System.Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream resource
                            |> Option.ofObj
                            |> Option.defaultWith (fun () -> invalidOp ("Missing bundled resource: " + resource))

                        use output =
                            new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)

                        source.CopyTo output
                        output.Flush true

                    try
                        File.Move(temporary, target)
                    with :? IOException when File.Exists target ->
                        ()
                finally
                    if File.Exists temporary then
                        File.Delete temporary

        install "config.json" "Galatea.default-config.json"
        install "seed.md" "Galatea.seed.md"

    let initialize path =
        // Missing configuration for an existing store is an error, not permission
        // to replace its provider or authority settings with defaults.
        if not (File.Exists(Path.Combine(path, "store", "agent.sqlite"))) then
            installDefaults path
