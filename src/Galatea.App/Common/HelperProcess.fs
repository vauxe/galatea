namespace Galatea.App.Common

open System
open System.Diagnostics
open System.IO
open System.Reflection

module internal HelperProcess =
    let startInfo arguments =
        let assembly = Assembly.GetExecutingAssembly().Location
        let directory = Path.GetDirectoryName assembly |> Option.ofObj |> Option.get

        let name = Path.GetFileNameWithoutExtension assembly |> nonNull

        let executable =
            Path.Combine(directory, name + (if OperatingSystem.IsWindows() then ".exe" else ""))

        let info =
            ProcessStartInfo(
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            )

        if File.Exists executable then
            info.FileName <- executable
        else
            info.FileName <- "dotnet"
            info.ArgumentList.Add assembly

        arguments |> List.iter info.ArgumentList.Add
        info
