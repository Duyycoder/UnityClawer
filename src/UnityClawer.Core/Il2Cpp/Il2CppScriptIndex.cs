using System.Text.Json;

namespace UnityClawer.Core.Il2Cpp;

/// <summary>
/// The address maps Il2CppDumper writes to <c>script.json</c>.
/// </summary>
/// <remarks>
/// The file routinely exceeds 100 MB, so it is walked with <see cref="Utf8JsonReader"/>
/// and only the four address tables are retained. Everything else is skipped without
/// materialising a document tree.
/// </remarks>
public sealed class Il2CppScriptIndex
{
    private Il2CppScriptIndex()
    {
    }

    /// <summary>String literal storage: address to literal value.</summary>
    public Dictionary<ulong, string> Strings { get; } = [];

    /// <summary>Metadata usage slots for types and fields.</summary>
    public Dictionary<ulong, string> Metadata { get; } = [];

    /// <summary>Metadata usage slots holding a <c>MethodInfo*</c>.</summary>
    public Dictionary<ulong, string> MetadataMethods { get; } = [];

    /// <summary>Compiled method entry points.</summary>
    public Dictionary<ulong, string> Methods { get; } = [];

    /// <summary>The C prototype of each compiled method, which is what tells overloads apart.</summary>
    public Dictionary<ulong, string> MethodSignatures { get; } = [];

    public int Count => Strings.Count + Metadata.Count + MetadataMethods.Count + Methods.Count;

    public static Il2CppScriptIndex Load(string scriptJsonPath)
    {
        Il2CppScriptIndex index = new();
        byte[] content = File.ReadAllBytes(scriptJsonPath);
        Utf8JsonReader reader = new(content, new JsonReaderOptions { CommentHandling = JsonCommentHandling.Skip });

        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName)
            {
                continue;
            }

            string property = reader.GetString() ?? string.Empty;
            Dictionary<ulong, string>? target = property switch
            {
                "ScriptString" => index.Strings,
                "ScriptMetadata" => index.Metadata,
                "ScriptMetadataMethod" => index.MetadataMethods,
                "ScriptMethod" => index.Methods,
                _ => null,
            };

            if (target is null)
            {
                reader.Read();
                reader.Skip();
                continue;
            }

            bool preferValue = property == "ScriptString";
            ReadEntries(ref reader, target, preferValue, property == "ScriptMethod" ? index.MethodSignatures : null);
        }

        return index;
    }

    private static void ReadEntries(
        ref Utf8JsonReader reader,
        Dictionary<ulong, string> target,
        bool preferValue,
        Dictionary<ulong, string>? signatures)
    {
        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
        {
            return;
        }

        while (reader.Read() && reader.TokenType == JsonTokenType.StartObject)
        {
            ulong address = 0;
            string? text = null;
            string? signature = null;
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                string field = reader.GetString() ?? string.Empty;
                reader.Read();
                switch (field)
                {
                    case "Address":
                        address = reader.TokenType == JsonTokenType.Number && reader.TryGetUInt64(out ulong parsed)
                            ? parsed
                            : 0;
                        break;
                    case "Signature" when signatures is not null:
                        signature = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    case "Value" when preferValue:
                    case "Name" when !preferValue:
                        text = reader.TokenType == JsonTokenType.String ? reader.GetString() : null;
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            if (address != 0 && text is not null)
            {
                target[address] = text;
                if (signature is not null)
                {
                    signatures![address] = signature;
                }
            }
        }
    }
}
