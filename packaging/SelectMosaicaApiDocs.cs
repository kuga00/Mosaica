using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

// Compiler XML includes private and internal documentation. Use the exact
// compiler IDs so overloads with different accessibility stay separate.
var destination = Directory.CreateDirectory(args[0]);
foreach (var dll in args.Skip(1))
{
    var reference = MetadataReference.CreateFromFile(dll);
    var compilation = CSharpCompilation.Create("Documentation", references: [reference]);
    var assembly = (IAssemblySymbol)compilation.GetAssemblyOrModuleSymbol(reference)!;
    var ids = Types(assembly.GlobalNamespace)
        .Where(type => type.DeclaredAccessibility == Accessibility.Public)
        .SelectMany(type => type.GetMembers().Append(type))
        .Where(symbol => symbol.DeclaredAccessibility == Accessibility.Public)
        .Select(symbol => symbol.GetDocumentationCommentId()).ToHashSet();
    var path = Path.ChangeExtension(dll, ".xml");
    var doc = XDocument.Load(path);
    doc.Root!.Element("members")!.Elements("member")
        .Where(m => !ids.Contains(m.Attribute("name")!.Value)).Remove();
    doc.Save(Path.Combine(destination.FullName, Path.GetFileName(path)));
}

static IEnumerable<INamedTypeSymbol> Types(INamespaceSymbol ns) =>
    ns.GetTypeMembers().Concat(ns.GetNamespaceMembers().SelectMany(Types));
