using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

if (args is ["--self-test"])
{
    const string sample = "using LightlessSync.API; class Test { string label = \"Your Lightless Settings\"; string uri = \"https://discord.gg/Lightless\"; string ipc = \"LightlessSync.GetHandledAddresses\"; string source = \"Lightless.Intoner/v1/\"; string example = $\"Lightless has {1} users\"; }";
    var result = new DisplayBranding().Visit(CSharpSyntaxTree.ParseText(sample).GetRoot())!.ToFullString();
    foreach (var expected in new[] { "Your AetherSync Settings", "AetherSync has {1} users", "https://discord.gg/Lightless", "LightlessSync.GetHandledAddresses", "Lightless.Intoner/v1/", "using LightlessSync.API;" })
        if (!result.Contains(expected, StringComparison.Ordinal)) throw new InvalidOperationException("Branding boundary regression: " + expected);
    Console.WriteLine("Display branding tests passed; URLs, IPC, technical identifiers and API namespaces preserved.");
    return;
}
var check = args is ["--check", _];
if (args.Length != 1 && !check) throw new ArgumentException("Supply the generated client directory or --self-test.");
int changed = 0;
foreach (var path in Directory.EnumerateFiles(args[check ? 1 : 0], "*.cs", SearchOption.AllDirectories))
{
    if (path.Split(Path.DirectorySeparatorChar).Any(part => part is "bin" or "obj")) continue;
    var source = File.ReadAllText(path);
    var root = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview)).GetRoot();
    var output = new DisplayBranding().Visit(root)!.ToFullString();
    if (source == output) continue;
    if (check) throw new InvalidOperationException("Unbranded display text remains: " + path);
    File.WriteAllText(path, output, new UTF8Encoding(false));
    changed++;
}
Console.WriteLine($"Branded display strings in {changed} client files.");

sealed class DisplayBranding : CSharpSyntaxRewriter
{
    // Product prose only. Technical names, paths, headers and upstream URLs remain valid.
    private static readonly Regex Product = new(@"(?<![\w./:\\-])(?:Lightless(?: Sync)?|LIGHTLESS(?: SYNC)?)(?![\w./:\\-])");
    private static string Brand(string value)
    {
        if (value.Contains("://", StringComparison.Ordinal)) return value;
        value = value.Replace(@"C:\LightlessStorage", @"C:\AetherSyncStorage", StringComparison.Ordinal);
        return Product.Replace(value, match => match.Value == match.Value.ToUpperInvariant() ? "AETHERSYNC" : "AetherSync");
    }
    public override SyntaxNode? VisitLiteralExpression(LiteralExpressionSyntax node)
    {
        if (!node.IsKind(SyntaxKind.StringLiteralExpression)) return base.VisitLiteralExpression(node);
        var value = Brand(node.Token.ValueText);
        return value == node.Token.ValueText ? node : node.WithToken(SyntaxFactory.Literal(value).WithLeadingTrivia(node.Token.LeadingTrivia).WithTrailingTrivia(node.Token.TrailingTrivia));
    }
    public override SyntaxNode? VisitInterpolatedStringText(InterpolatedStringTextSyntax node)
    {
        var token = node.TextToken;
        var text = Brand(token.Text);
        return text == token.Text ? node : node.WithTextToken(SyntaxFactory.Token(token.LeadingTrivia, token.Kind(), text, Brand(token.ValueText), token.TrailingTrivia));
    }
}
