using System.IO;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Soenneker.Ofr.Runners.OpenApiClient.Utils;

namespace Soenneker.Ofr.Runners.OpenApiClient.Tests;

public sealed class OfrOpenApiClientRunnerTests
{
    [Test]
    public async Task ParsesReferenceAndBlocksContractLoss()
    {
        var paths = new JsonObject();
        var schemas = new JsonObject();
        ReferenceSource.Add(paths, schemas, "/series/test", """
            <li><strong>mnemonic -</strong> This parameter is required.</li>
            <pre>[{"value":1},
            ...
            ]</pre>
            """);
        JsonObject spec = Utils.OpenApi.Document(paths, schemas);
        await Assert.That(schemas["SeriesTestItem"]!["properties"]!["value"]!["type"]!.ToString()).IsEqualTo("number");
        ContractGuard.Validate(spec, null);
        JsonObject next = spec.DeepClone().AsObject();
        ContractGuard.Validate(next, spec);
        next["paths"] = new JsonObject { ["/other"] = JsonNode.Parse("""{"get":{"responses":{"200":{"description":"OK"}}}}""") };
        await Assert.That(() => ContractGuard.Validate(next, spec)).Throws<InvalidDataException>();
    }
}






