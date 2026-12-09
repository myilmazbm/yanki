using System.Text.Json;

namespace Yanki.LoadTools.Tests;

/// <summary>
/// The test node (<c>yanki-testnode</c>, M4 line 8's measured node and the web flows' node) runs with the product's runtime
/// configuration (m4-testnode-runtime): the first unrecorded line-8 run measured a test node on workstation GC with one
/// heap while <c>yanki.exe</c> runs server GC without DATAS, and its acknowledgement tail measured that difference, not
/// the product. The test compares the two BUILT files (both are copied next to the tests: this project references the
/// test node, which references the product), so any property the product's project gains later must reach the test node
/// too, or this fails naming it.
/// </summary>
public sealed class TestNodeRuntimeConfigurationTests
{
    [Fact]
    public void The_test_node_runs_with_the_products_runtime_configuration()
    {
        JsonElement product = RuntimeOptions("yanki.runtimeconfig.json");
        JsonElement testNode = RuntimeOptions("yanki-testnode.runtimeconfig.json");

        List<string> differences = [];
        Compare("runtimeOptions", product, testNode, differences);

        Assert.True(
            differences.Count == 0,
            "yanki-testnode.runtimeconfig.json differs from yanki.runtimeconfig.json: " + string.Join("; ", differences));

        // The comparison is not vacuous: the product's file holds the collector settings the test node must share.
        Assert.True(product.GetProperty("configProperties").GetProperty("System.GC.Server").GetBoolean());
    }

    private static JsonElement RuntimeOptions(string file)
    {
        string path = Path.Combine(AppContext.BaseDirectory, file);
        using JsonDocument document = JsonDocument.Parse(File.ReadAllText(path));
        return document.RootElement.GetProperty("runtimeOptions").Clone();
    }

    /// <summary>Every property of both sides, by path; an array (the frameworks) compares element by element.</summary>
    private static void Compare(string path, JsonElement product, JsonElement testNode, List<string> differences)
    {
        if (product.ValueKind != testNode.ValueKind)
        {
            differences.Add($"{path}: product {product.GetRawText()}, test node {testNode.GetRawText()}");
            return;
        }

        switch (product.ValueKind)
        {
            case JsonValueKind.Object:
                var productNames = product.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
                var testNodeNames = testNode.EnumerateObject().Select(static p => p.Name).ToHashSet(StringComparer.Ordinal);
                foreach (string name in productNames.Union(testNodeNames).Order(StringComparer.Ordinal))
                {
                    string child = path + "." + name;
                    if (!testNodeNames.Contains(name))
                    {
                        differences.Add($"{child}: product {product.GetProperty(name).GetRawText()}, test node (absent)");
                    }
                    else if (!productNames.Contains(name))
                    {
                        differences.Add($"{child}: product (absent), test node {testNode.GetProperty(name).GetRawText()}");
                    }
                    else
                    {
                        Compare(child, product.GetProperty(name), testNode.GetProperty(name), differences);
                    }
                }

                break;
            case JsonValueKind.Array:
                int productLength = product.GetArrayLength();
                int testNodeLength = testNode.GetArrayLength();
                if (productLength != testNodeLength)
                {
                    differences.Add($"{path}: product {product.GetRawText()}, test node {testNode.GetRawText()}");
                    break;
                }

                for (int i = 0; i < productLength; i++)
                {
                    Compare($"{path}[{i}]", product[i], testNode[i], differences);
                }

                break;
            default:
                if (product.GetRawText() != testNode.GetRawText())
                {
                    differences.Add($"{path}: product {product.GetRawText()}, test node {testNode.GetRawText()}");
                }

                break;
        }
    }
}
