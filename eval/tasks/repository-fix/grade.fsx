open System
open System.Diagnostics
open System.IO
open System.Text.Json

let workspace = fsi.CommandLineArgs[1]

let driver =
    Path.Combine(Path.GetTempPath(), "galatea-grade-" + Guid.NewGuid().ToString("N") + ".fsx")

let mutable verdict = 0

try
    let source = Path.Combine(workspace, "Pricing.fsx") |> JsonSerializer.Serialize

    File.WriteAllText(
        driver,
        "#load "
        + source
        + "\n"
        + "let cases = [ [], 0.0; [2.5], 2.5; [1.0; 2.0; -0.5], 2.5 ]\nfor input, expected in cases do\n    if Pricing.total input <> expected then failwith \"Incorrect total\"\n"
    )

    let start = ProcessStartInfo("dotnet", UseShellExecute = false)

    for arg in [ "fsi"; driver ] do
        start.ArgumentList.Add arg

    use child = Process.Start start

    if not (child.WaitForExit 30000) then
        child.Kill true
        child.WaitForExit()
        verdict <- 2
    elif child.ExitCode <> 0 then
        verdict <- 1
finally
    File.Delete driver

exit verdict
