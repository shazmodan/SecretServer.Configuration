namespace Shazmodan.SecretServer.Configuration

open System
open System.Text

/// A reference to one field of one secret, parsed from a placeholder.
type internal PlaceholderRef =
    { SecretId: int
      Field: string
      Optional: bool }

type internal Segment =
    | Literal of string
    | Ref of PlaceholderRef

/// Parsing of `${secretserver:<id>:<field>}` placeholders inside configuration values.
/// `$${secretserver:` is an escape that produces the literal text `${secretserver:`.
module internal Placeholders =

    [<Literal>]
    let Prefix = "${secretserver:"

    [<Literal>]
    let EscapedPrefix = "$${secretserver:"

    let private isSlugChar (c: char) =
        (c >= 'a' && c <= 'z')
        || (c >= 'A' && c <= 'Z')
        || (c >= '0' && c <= '9')
        || c = '-'
        || c = '_'

    /// True if the value mentions the placeholder prefix at all (including escaped occurrences).
    let mentionsPlaceholder (value: string) =
        not (isNull value)
        && value.IndexOf(Prefix, StringComparison.OrdinalIgnoreCase) >= 0

    let private startsAt (value: string) (index: int) (token: string) =
        index + token.Length <= value.Length
        && String.Compare(value, index, token, 0, token.Length, StringComparison.OrdinalIgnoreCase) = 0

    /// Parses the inside of a placeholder (`<id>:<field>` or `<id>:<field>?`).
    let private parseInner (inner: string) : PlaceholderRef option =
        let parts = inner.Split(':')

        if parts.Length <> 2 then
            None
        else
            let idText = parts[0]
            let fieldText = parts[1]
            let optional = fieldText.EndsWith("?", StringComparison.Ordinal)
            let field = if optional then fieldText.Substring(0, fieldText.Length - 1) else fieldText

            let idOk =
                idText.Length > 0
                && idText.Length <= 9
                && idText |> Seq.forall (fun c -> c >= '0' && c <= '9')

            if not idOk || field.Length = 0 || not (field |> Seq.forall isSlugChar) then
                None
            else
                let id = Int32.Parse(idText, Globalization.CultureInfo.InvariantCulture)

                if id <= 0 then
                    None
                else
                    Some
                        { SecretId = id
                          Field = field
                          Optional = optional }

    /// Splits a configuration value into literal text and placeholder references.
    /// The error message never contains any part of the value, because the value may itself be sensitive.
    let parse (value: string) : Result<Segment list, string> =
        let segments = ResizeArray<Segment>()
        let literal = StringBuilder()

        let flushLiteral () =
            if literal.Length > 0 then
                segments.Add(Literal(literal.ToString()))
                literal.Clear() |> ignore

        let rec loop (i: int) : Result<unit, string> =
            if i >= value.Length then
                Ok()
            elif startsAt value i EscapedPrefix then
                // `$${secretserver:` -> literal `${secretserver:` (keeping the original casing after the `$`).
                literal.Append(value, i + 1, Prefix.Length) |> ignore
                loop (i + EscapedPrefix.Length)
            elif startsAt value i Prefix then
                let innerStart = i + Prefix.Length
                let close = value.IndexOf('}', innerStart)

                if close < 0 then
                    Error(sprintf "unterminated Secret Server placeholder at position %d" i)
                else
                    match parseInner (value.Substring(innerStart, close - innerStart)) with
                    | None ->
                        Error(
                            sprintf
                                "malformed Secret Server placeholder at position %d; expected ${secretserver:<secretId>:<fieldSlug>} or ${secretserver:<secretId>:<fieldSlug>?}"
                                i
                        )
                    | Some r ->
                        flushLiteral ()
                        segments.Add(Ref r)
                        loop (close + 1)
            else
                literal.Append(value[i]) |> ignore
                loop (i + 1)

        match loop 0 with
        | Error e -> Error e
        | Ok() ->
            flushLiteral ()
            Ok(List.ofSeq segments)

    /// Joins segments back together, asking `resolve` for each reference's value.
    let render (resolve: PlaceholderRef -> string) (segments: Segment list) =
        let sb = StringBuilder()

        for s in segments do
            match s with
            | Literal text -> sb.Append(text) |> ignore
            | Ref r -> sb.Append(resolve r) |> ignore

        sb.ToString()
