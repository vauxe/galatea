namespace Galatea.Tui

open System
open System.Text.RegularExpressions

[<RequireQualifiedAccess>]
type ConversationLink =
    | Web of Uri
    | File of path: string * line: int

module ConversationLinks =
    /// Web addresses open in the browser; file locations are shown so the user can open or reference them.
    let parse (target: string) =
        if
            String.IsNullOrWhiteSpace target
            || target |> Seq.exists Char.IsControl
            || target.StartsWith('#')
        then
            None
        else
            let absolute =
                match Uri.TryCreate(target, UriKind.Absolute) with
                | true, uri -> Option.ofObj uri
                | _ -> None

            match absolute with
            | Some uri when uri.Scheme = Uri.UriSchemeHttp || uri.Scheme = Uri.UriSchemeHttps ->
                Some(ConversationLink.Web uri)
            | _ ->
                let location =
                    Regex.Match(
                        target,
                        @"^(.*?)(?::|#L)([1-9][0-9]*)(?:[-:].*)?$",
                        RegexOptions.None,
                        TimeSpan.FromMilliseconds 50.
                    )

                let file =
                    if location.Success then
                        location.Groups[1].Value
                    else
                        target.Split('#')[0]

                let path = Uri.UnescapeDataString file

                let scheme =
                    Regex.IsMatch(path, @"^[A-Za-z][A-Za-z0-9+.-]*:", RegexOptions.None, TimeSpan.FromMilliseconds 50.)

                let drive =
                    path.Length > 2
                    && Char.IsLetter path[0]
                    && path[1] = ':'
                    && (path[2] = '/' || path[2] = '\\')

                let line =
                    if location.Success then
                        match Int32.TryParse location.Groups[2].Value with
                        | true, value -> Some value
                        | _ -> None
                    else
                        Some 1

                match line with
                | None -> None
                | Some _ when
                    String.IsNullOrWhiteSpace path
                    || path |> Seq.exists Char.IsControl
                    || scheme && not drive
                    ->
                    None
                | Some lineNumber -> Some(ConversationLink.File(path, lineNumber))
