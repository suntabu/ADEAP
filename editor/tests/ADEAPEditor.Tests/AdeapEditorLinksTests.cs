using AdeapEditor.Core;
using Xunit;

namespace AdeapEditor.Tests;

public sealed class AdeapEditorLinksTests
{
    [Fact]
    public void Package_link_uses_the_current_typed_uri_and_digest_and_utf16_span()
    {
        const string path = "package/agent.manifest.json";
        const string target = "package/snapshot.v1.json";
        const string digest = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
        string source = """
            {
              "kind": "AgentManifest", "name": "示例😀", "target": { "kind": "agent", "id": "urn:agent:example" },
              "currentSnapshot": { "uri": "snapsh\u006ft.v1.json", "digest": "DIGEST" },
              "other": { "uri": "snapshot.v1.json", "digest": "DIGEST" }
            }
            """.Replace("DIGEST", digest, StringComparison.Ordinal).ReplaceLineEndings("\r\n");
        var reference = new AdeapPackageReference(path, "/currentSnapshot", "snapshot.v1.json", digest, target,
            AdeapReferenceStatus.Verified, digest, null) { ExpectedIdentity = ("agent", "urn:agent:example") };

        var link = Assert.Single(AdeapEditorLinks.Build(source, path,
            [reference, reference, reference with { FromPath = "other/agent.manifest.json" },
                reference with { JsonPointer = "/other" }]));

        Assert.Equal("/currentSnapshot/uri", link.Pointer);
        Assert.Equal(target, link.TargetPath);
        Assert.Null(link.TargetPointer);
        Assert.Equal("\"snapsh\\u006ft.v1.json\"", source.Substring(link.Offset, link.Length));
        Assert.Empty(AdeapEditorLinks.Build(source.Replace(".v1.json", ".v2.json"), path, [reference]));
        Assert.Empty(AdeapEditorLinks.Build(source.Replace(digest, "sha256:" + new string('b', 64)), path, [reference]));
        Assert.Empty(AdeapEditorLinks.Build(source.Replace("AgentManifest", "AgentDefinition"), path, [reference]));
        Assert.Null(Assert.Single(AdeapEditorLinks.Build(source, path,
            [reference with { Status = AdeapReferenceStatus.OutsideRoot }])).TargetPath);
    }

    [Fact]
    public void Manifest_draft_link_follows_identity_without_a_content_digest()
    {
        const string source = """
            {
              "kind": "AgentManifest",
              "target": { "kind": "group", "id": "urn:group:example" },
              "definition": { "uri": "agent.definition.json" }
            }
            """;
        const string path = "package/agent.manifest.json";
        const string target = "package/agent.definition.json";
        var reference = new AdeapPackageReference(path, "/definition", "agent.definition.json", null, target,
            AdeapReferenceStatus.Verified, null, null) { ExpectedIdentity = ("group", "urn:group:example") };

        Assert.Equal(target, Assert.Single(AdeapEditorLinks.Build(source, path, [reference])).TargetPath);
        Assert.Empty(AdeapEditorLinks.Build(source.Replace("urn:group:example", "urn:group:other"), path, [reference]));
        Assert.Empty(AdeapEditorLinks.Build(source.Replace("\"group\"", "\"agent\""), path, [reference]));
        Assert.Null(Assert.Single(AdeapEditorLinks.Build(source, path,
            [reference with { Status = AdeapReferenceStatus.TargetMismatch }])).TargetPath);
    }

    [Fact]
    public void Embedded_pointer_resolves_escapes_and_returns_the_entire_target_module_span()
    {
        const string source = """
            {
              "kind": "AgentDefinition",
              "capability": {
                "inputSchema": {
                  "$defs": { "组/a~\"": { "type": "object", "properties": { "value": true } } },
                  "properties": { "value": { "$ref": "#/$defs/%E7%BB%84~1a~0%22" } },
                  "default": { "$ref": "#/$defs/%E7%BB%84~1a~0%22" }
                }
              },
              "model": { "parameters": { "$ref": "#/$defs/%E7%BB%84~1a~0%22" } }
            }
            """;
        const string file = "agent.definition.json";

        var link = Assert.Single(AdeapEditorLinks.Build(source, file, []));

        Assert.Equal("/capability/inputSchema/properties/value/$ref", link.Pointer);
        Assert.Equal("\"#/$defs/%E7%BB%84~1a~0%22\"", source.Substring(link.Offset, link.Length));
        Assert.Equal(file, link.TargetPath);
        Assert.Equal("/capability/inputSchema/$defs/组~1a~0\"", link.TargetPointer);
        var target = AdeapEditorLinks.FindTarget(source, link.TargetPointer!).GetValueOrDefault();
        Assert.Equal("\"组/a~\\\"\"", source.Substring(target.Offset, target.Length));
        Assert.Equal("\"组/a~\\\"\": { \"type\": \"object\", \"properties\": { \"value\": true } }",
            source[target.Offset..target.EndOffset]);
    }

    [Fact]
    public void Embedded_fragments_stay_within_the_active_schema_resource()
    {
        const string source = """
            {
              "kind": "AgentDefinition",
              "tools": [{ "inputSchema": {
                "$defs": {
                  "common": true,
                  "nested": { "$id": "child.json", "$defs": { "own": false }, "properties": {
                    "own": { "$ref": "#/$defs/own" }, "parent": { "$ref": "#/$defs/common" }
                  } },
                  "ambiguous": { "$id": "child.json#anchor", "$ref": "#" }
                },
                "properties": {
                  "boundary": { "$ref": "#/$defs/nested/$defs/own" },
                  "remote": { "$ref": "https://example.invalid/#/$defs/common" },
                  "invalidEncoding": { "$ref": "#/$defs/%FE" },
                  "invalidEscape": { "$ref": "#/$defs/%X0" }
                }
              } }]
            }
            """;

        var link = Assert.Single(AdeapEditorLinks.Build(source, "agent.definition.json", []));

        Assert.Equal("/tools/0/inputSchema/$defs/nested/properties/own/$ref", link.Pointer);
        Assert.Equal("/tools/0/inputSchema/$defs/nested/$defs/own", link.TargetPointer);
    }

    [Fact]
    public void Target_lookup_refuses_absent_noncanonical_or_ambiguous_pointers()
    {
        const string source = """{ "items": [ { "name": "example" } ] }""";
        Assert.Null(AdeapEditorLinks.FindTarget(source, "/items/00"));
        Assert.Null(AdeapEditorLinks.FindTarget(source, "/items/0/missing"));
        Assert.Null(AdeapEditorLinks.FindTarget(source, "/items/~2"));
        Assert.Null(AdeapEditorLinks.FindTarget("""{ "items": 0, "items": 1 }""", "/items"));
        var target = AdeapEditorLinks.FindTarget(source, "/items/0").GetValueOrDefault();
        Assert.Equal("{", source.Substring(target.Offset, target.Length));
        Assert.Equal("{ \"name\": \"example\" }", source[target.Offset..target.EndOffset]);
    }
}
