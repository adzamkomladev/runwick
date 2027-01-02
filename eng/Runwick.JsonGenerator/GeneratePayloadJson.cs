using Microsoft.Build.Framework;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Runwick.Generators;

public sealed class GeneratePayloadJson : Microsoft.Build.Utilities.Task
{
    [Required] public ITaskItem[] Sources { get; set; } = [];
    [Required] public ITaskItem[] References { get; set; } = [];
    [Required] public string AssemblyName { get; set; } = "";
    [Required] public string OutputFile { get; set; } = "";
    public string[] Constants { get; set; } = [];

    public override bool Execute()
    {
        var options = new CSharpParseOptions(preprocessorSymbols: Constants);
        var trees = Sources.Select(s => CSharpSyntaxTree.ParseText(File.ReadAllText(s.ItemSpec), options, s.ItemSpec));
        var references = References.Select(r => MetadataReference.CreateFromFile(r.ItemSpec));
        var compilation = CSharpCompilation.Create(AssemblyName, trees, references);
        File.WriteAllText(OutputFile, new Payloads(compilation).Generate());
        return true;
    }
}
