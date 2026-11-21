namespace Galatea.Tui

open System
open System.IO
open System.Text
open System.Text.Json
open Galatea.Avatar
open Galatea.App.Common
open Galatea.App.Common.ResultWorkflow

type ClientPreferences = { avatar: AvatarOptions option }

/// Local presentation preferences, read once at startup. Callers choose the
/// exact path; this module neither looks up application data nor writes it.
module ClientPreferences =
    let defaults: ClientPreferences = { avatar = None }

    /// Wire shape of `tui.json`. Legacy presentation keys are accepted and ignored on load.
    type File =
        { avatar: JsonElement option
          appearance: string option
          color_enabled: bool option
          simple_symbols: bool option }

    let private requireAbsolute path =
        check
            (not (String.IsNullOrWhiteSpace path) && Path.IsPathFullyQualified path)
            "Preferences path must be absolute."

    let private maximumBytes = 65_536L

    let private strictUtf8 = UTF8Encoding(false, true)

    /// The text of the preferences file, or None when no file exists. Only platform I/O failures are caught.
    let private readFile path =
        try
            if not (File.Exists path) then
                Ok None
            elif (File.GetAttributes path).HasFlag FileAttributes.ReparsePoint then
                Error "Preferences file cannot be a link."
            else
                use input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

                if input.Length > maximumBytes then
                    Error "Preferences exceed 64 KiB."
                else
                    let bytes = Array.zeroCreate<byte> (int input.Length)
                    input.ReadExactly bytes

                    if input.Length <> bytes.LongLength then
                        Error "Preferences changed while reading."
                    else
                        try
                            Ok(Some(strictUtf8.GetString bytes))
                        with :? DecoderFallbackException ->
                            Error "Preferences must be valid UTF-8."
        with
        | :? IOException as failure -> Error failure.Message
        | :? UnauthorizedAccessException as failure -> Error failure.Message

    let private fromFile (file: File) : Result<ClientPreferences, string> =
        result {
            let! avatar =
                match file.avatar with
                | None -> Ok None
                | Some element ->
                    AvatarOptions.tryParse element
                    |> Result.mapError (fun reason ->
                        if reason.StartsWith("$", StringComparison.Ordinal) then
                            "$.avatar" + reason.Substring 1
                        else
                            "$.avatar." + reason)

            return { avatar = avatar }
        }

    let load path =
        result {
            do! requireAbsolute path

            match! readFile path with
            | None -> return defaults
            | Some text ->
                let! file = StrictJson.decode<File> text
                return! fromFile file
        }
