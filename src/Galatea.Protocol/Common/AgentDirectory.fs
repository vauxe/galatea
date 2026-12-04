namespace Galatea.App.Common

open System
open System.IO

module AgentDirectory =
    let internal resolvePath home (galateaHome: string option) =
        let resolved =
            match galateaHome with
            | Some value when value <> "" ->
                if not (Path.IsPathFullyQualified value) then
                    invalidArg "galateaHome" "GALATEA_HOME must be an absolute path when set."

                value
            | _ -> Path.Combine(home, ".galatea")

        if not (Path.IsPathFullyQualified resolved) then
            invalidOp "The operating system did not provide an absolute user home directory for Galatea data."

        resolved

    let defaultPath () =
        resolvePath
            (Environment.GetFolderPath Environment.SpecialFolder.UserProfile)
            (Environment.GetEnvironmentVariable "GALATEA_HOME" |> Option.ofObj)

    let chatGptAuthPath directory =
        Path.Combine(directory, "chatgpt", "default.json")

    let defaultChatGptAuthPath () = chatGptAuthPath (defaultPath ())

    let internal validProviderName (name: string) =
        name.Length >= 1
        && name.Length <= 64
        && Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_' || c = '-') name

    let apiKeyPath directory provider =
        if validProviderName provider then
            Ok(Path.Combine(directory, "keys", provider + "-" + Guid.NewGuid().ToString("N") + ".key"))
        else
            Error "Invalid provider name for an API key file."

    type private ResourceAnchor = ResourceAnchor

    let internal openDefaultConfig () =
        typeof<ResourceAnchor>.Assembly.GetManifestResourceStream "Galatea.default-config.json"
        |> Option.ofObj
        |> Option.defaultWith (fun () -> invalidOp "Missing bundled configuration.")

    let internal installDefaults path =
        Directory.CreateDirectory(path, UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute)
        |> ignore

        let target = Path.Combine(path, "config.json")

        if not (File.Exists target) then
            let temporary = Path.Combine(path, ".config.json." + Guid.NewGuid().ToString("N"))

            try
                do
                    use source = openDefaultConfig ()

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

    let initialize path =
        // Missing configuration for an existing store is an error, not permission
        // to replace its provider or authority settings with defaults.
        if not (Galatea.HostPaths.hasDatabase (Path.Combine(path, "agent"))) then
            installDefaults path
