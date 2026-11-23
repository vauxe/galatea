namespace Galatea.App.Tools

open System.IO

type internal CommandPlan =
    { program: string
      arguments: string list
      hostWorkingDirectory: string }

module internal ExecutionEnvironment =
    let private shell () =
        [ "/bin/bash"
          "/usr/bin/bash"
          "/usr/local/bin/bash"
          "/opt/homebrew/bin/bash" ]
        |> List.tryFind File.Exists
        |> Option.defaultValue "/bin/sh"

    let plan sandbox (workingDirectory: string) command =
        if not (Path.IsPathFullyQualified workingDirectory && Directory.Exists workingDirectory) then
            Error $"The working directory does not exist: %s{workingDirectory}"
        else
            Sandbox.command sandbox workingDirectory (Path.GetTempPath()) (shell ()) command
            |> Result.map (fun (program, arguments, realWorkdir) ->
                { program = program
                  arguments = arguments
                  hostWorkingDirectory = realWorkdir })
