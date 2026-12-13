namespace Galatea.Tui

open System
open System.Globalization
open System.Text.RegularExpressions

[<RequireQualifiedAccess>]
[<NoComparison>]
type ConversationLink =
    | Web of Uri
    | File of path: string * line: int

module ConversationLinks =
    let private options = RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking
    let private timeout = TimeSpan.FromMilliseconds 50.

    let private fileLocation =
        Regex(@"^(.*?)(?::|#L)([1-9][0-9]*)(?:[-:].*)?$", options, timeout)

    let private uriScheme = Regex(@"^[A-Za-z][A-Za-z0-9+.-]*:", options, timeout)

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
                let location = fileLocation.Match target

                let file =
                    if location.Success then
                        location.Groups[1].Value
                    else
                        target.Split('#')[0]

                let path = Uri.UnescapeDataString file

                let scheme = uriScheme.IsMatch path

                let drive =
                    path.Length > 2
                    && Char.IsLetter path[0]
                    && path[1] = ':'
                    && (path[2] = '/' || path[2] = '\\')

                let line =
                    if location.Success then
                        match
                            Int32.TryParse(
                                location.Groups[2].ValueSpan,
                                NumberStyles.Integer,
                                CultureInfo.InvariantCulture
                            )
                        with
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
