module PlaceholderTests

open Xunit
open FsCheck
open FsCheck.FSharp
open FsCheck.Xunit
open Shazmodan.SecretServer.Configuration

let private ref' id field optional =
    Ref
        { SecretId = id
          Field = field
          Optional = optional }

let private parseOk value =
    match Placeholders.parse value with
    | Ok segments -> segments
    | Error e -> failwithf "expected Ok, got Error %s" e

[<Fact>]
let ``whole-value placeholder`` () =
    Assert.Equal<Segment list>([ ref' 1234 "password" false ], parseOk "${secretserver:1234:password}")

[<Fact>]
let ``embedded placeholders keep surrounding text`` () =
    let segments = parseOk "Server=db;User Id=${secretserver:7:username};Password=${secretserver:7:password};"

    Assert.Equal<Segment list>(
        [ Literal "Server=db;User Id="
          ref' 7 "username" false
          Literal ";Password="
          ref' 7 "password" false
          Literal ";" ],
        segments
    )

[<Fact>]
let ``trailing question mark marks a placeholder optional`` () =
    Assert.Equal<Segment list>([ ref' 5 "api-key" true ], parseOk "${secretserver:5:api-key?}")

[<Fact>]
let ``prefix is case-insensitive`` () =
    Assert.Equal<Segment list>([ ref' 5 "password" false ], parseOk "${SecretServer:5:password}")

[<Fact>]
let ``double dollar escapes a placeholder`` () =
    Assert.Equal<Segment list>([ Literal "${secretserver:5:password}" ], parseOk "$${secretserver:5:password}")

[<Fact>]
let ``other dollar-brace text is left alone`` () =
    Assert.Equal<Segment list>([ Literal "${other:thing} costs $5" ], parseOk "${other:thing} costs $5")

[<Theory>]
[<InlineData("${secretserver:abc:password}")>]
[<InlineData("${secretserver:0:password}")>]
[<InlineData("${secretserver:-1:password}")>]
[<InlineData("${secretserver:12:}")>]
[<InlineData("${secretserver:12}")>]
[<InlineData("${secretserver:12:pass word}")>]
[<InlineData("${secretserver:12:a:b}")>]
[<InlineData("${secretserver:1234567890:password}")>]
[<InlineData("${secretserver:12:password")>]
let ``malformed placeholders are errors that do not echo the value`` (value: string) =
    match Placeholders.parse value with
    | Ok _ -> failwith "expected an error"
    | Error e ->
        Assert.DoesNotContain("password", e.Replace("<fieldSlug>", ""))
        Assert.Contains("placeholder", e)

[<Property>]
let ``text without the prefix parses to itself`` (s: NonNull<string>) =
    let s = s.Get

    (not (Placeholders.mentionsPlaceholder s))
    ==> lazy
        (match Placeholders.parse s with
         | Ok [] -> s = ""
         | Ok [ Literal l ] -> l = s
         | _ -> false)

let private genRef =
    gen {
        let! id = Gen.choose (1, 999999999)
        let! field = Gen.elements [ "password"; "username"; "url"; "api-key"; "x_1"; "Notes" ]
        let! optional = Gen.elements [ true; false ]
        return ref' id field optional
    }

let private genLiteral =
    ArbMap.defaults
    |> ArbMap.generate<NonEmptyString>
    |> Gen.map (fun s -> s.Get.Replace("$", ""))
    |> Gen.filter (fun s -> s <> "")
    |> Gen.map Literal

let private normalize (segments: Segment list) =
    segments
    |> List.fold
        (fun acc s ->
            match acc, s with
            | Literal a :: rest, Literal b -> Literal(a + b) :: rest
            | _ -> s :: acc)
        []
    |> List.rev

let private toText (segments: Segment list) =
    segments
    |> List.map (function
        | Literal l -> l
        | Ref r -> sprintf "${secretserver:%d:%s%s}" r.SecretId r.Field (if r.Optional then "?" else ""))
    |> String.concat ""

[<Property>]
let ``parsing rendered segments gives the segments back`` () =
    Prop.forAll (Arb.fromGen (Gen.listOf (Gen.oneof [ genRef; genLiteral ]))) (fun segments ->
        Placeholders.parse (toText segments) = Ok(normalize segments))

[<Fact>]
let ``render substitutes references`` () =
    let segments = parseOk "a=${secretserver:1:x};b=${secretserver:2:y}"
    let text = Placeholders.render (fun r -> sprintf "<%d.%s>" r.SecretId r.Field) segments
    Assert.Equal("a=<1.x>;b=<2.y>", text)
