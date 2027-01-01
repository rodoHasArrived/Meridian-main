// Build src/Meridian.FSharp in Release. This offline diagnostic has no store or order access.
#I "../../src/Meridian.FSharp/bin/Release/net10.0"
#r "Meridian.Contracts.dll"
#r "Meridian.FSharp.Pricing.dll"
#r "Meridian.FSharp.dll"

open System
open System.IO
open System.Text.Json
open System.Text.Json.Serialization
open Meridian.Contracts.SecurityMaster
open Meridian.FSharp.Pricing.PriceSelection

[<CLIMutable>]
type Input = {
    AsOf: DateTimeOffset
    Hierarchy: SecurityPricingHierarchyDto
    SecurityCurrency: string
    [<JsonRequired>] TolerancePercent: decimal
    Observations: SecurityRawPriceDto array
}

let options = JsonSerializerOptions(WriteIndented=true,UnmappedMemberHandling=JsonUnmappedMemberHandling.Disallow,
                                    RespectRequiredConstructorParameters=true)
let printJson x = printfn "%s" (JsonSerializer.Serialize(x,options))

let example () =
    let at = DateTimeOffset(2026,1,5,16,0,0,TimeSpan.Zero)
    let sources = [|"Primary";"Secondary";"Evaluator";"Delayed"|]
    let entries = sources |> Array.mapi (fun i s -> PricingHierarchyEntryDto(i+1,s,s,1))
    let security = Guid.Parse "9f73db0e-7422-4149-991b-b722706a3118"
    let observation source price (days:int) =
        SecurityRawPriceDto(source,price,at.AddDays(-float days),SecurityPriceUnit.CurrencyPerUnit)
    { AsOf=at; SecurityCurrency="USD"; TolerancePercent=AdvisoryTolerancePercent
      Hierarchy=SecurityPricingHierarchyDto(security,null,entries,at.AddMonths(-1),"demo")
      Observations=[|observation "Primary" 150m 0; observation "Secondary" 101m 0
                     observation "Evaluator" 100m 0; observation "Delayed" 90m 3|] }

let preview (input: Input) =
    if isNull (box input) || isNull input.Hierarchy || input.Hierarchy.SecurityId = Guid.Empty ||
       input.AsOf = DateTimeOffset.MinValue || isNull input.Observations ||
       String.IsNullOrWhiteSpace input.SecurityCurrency then
        invalidArg (nameof input) "A dated hierarchy, security, currency and observation list are required."
    let hierarchy = input.Hierarchy
    let result =
        evaluate hierarchy.SecurityId hierarchy.AccountId input.SecurityCurrency hierarchy
            input.Observations input.AsOf input.TolerancePercent
    printJson {| AsOf=input.AsOf; SecurityId=hierarchy.SecurityId; AccountId=hierarchy.AccountId
                 Selected=result.Selected; Evidence=result.Evidence; Comparisons=result.Comparisons |}

try
    match fsi.CommandLineArgs |> Array.skip 1 with
    | [||] -> example () |> preview
    | [|"--example"|] -> example () |> printJson
    | [|path|] ->
        use stream = File.OpenRead path
        JsonSerializer.Deserialize<Input>(stream,options) |> preview
    | _ -> invalidArg "arguments" "Supply --example or a single fixture file."
with
| :? ArgumentException as ex -> eprintfn "%s" ex.Message; exit 2
| :? IOException as ex -> eprintfn "%s" ex.Message; exit 2
| :? JsonException as ex -> eprintfn "%s" ex.Message; exit 2
