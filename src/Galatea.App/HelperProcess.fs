namespace Galatea.App

open System
open System.Diagnostics
open System.IO
open System.Reflection

module internal HelperProcess =
    let startInfo arguments =
        let assembly = Assembly.GetExecutingAssembly().Location
        let directory = Path.GetDirectoryName assembly |> Option.ofObj |> Option.get

        let executable =
            Path.Combine(
                directory,
                if OperatingSystem.IsWindows() then
                    "Galatea.App.exe"
                else
                    "Galatea.App"
            )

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
