using System;
using System.Collections.Generic;
using System.Text.Encodings.Web;
using System.Text.Json;
using Soenneker.GraphQl.Schema.Conversion.Abstract;
using Soenneker.Utils.PooledStringBuilders;
using Soenneker.Extensions.String;

namespace Soenneker.GraphQl.Schema.Conversion;

/// <inheritdoc cref="IGraphQlSchemaConversionUtil" />
public sealed class GraphQlSchemaConversionUtil : IGraphQlSchemaConversionUtil
{
    public GraphQlSchemaConversionUtil()
    {
    }

    public string Convert(string introspectionJson, bool includeDescriptions = true)
    {
        if (introspectionJson.IsNullOrWhiteSpace())
            throw new ArgumentException("Introspection JSON is required.", nameof(introspectionJson));

        using JsonDocument document = JsonDocument.Parse(introspectionJson);
        return Convert(document, includeDescriptions);
    }

    public string Convert(JsonDocument introspectionDocument, bool includeDescriptions = true)
    {
        ArgumentNullException.ThrowIfNull(introspectionDocument);

        JsonElement schema = GetSchema(introspectionDocument.RootElement);
        var sb = new PooledStringBuilder(4096);
        try
        {
            AppendSchemaDefinition(ref sb, schema);
            if (TryGetArray(schema, "directives", out JsonElement directives))
            {
                foreach (JsonElement directive in directives.EnumerateArray())
                {
                    if (!ShouldSkipDirective(directive))
                        AppendDirective(ref sb, directive, includeDescriptions);
                }
            }

            if (!TryGetArray(schema, "types", out JsonElement types))
                throw new InvalidOperationException("The introspection schema did not contain a 'types' array.");

            foreach (JsonElement type in types.EnumerateArray())
            {
                string? name = GetOptionalString(type, "name");
                if (string.IsNullOrWhiteSpace(name) || name.StartsWith("__", StringComparison.Ordinal) ||
                    name is "String" or "Boolean" or "Int" or "Float" or "ID")
                    continue;

                switch (GetRequiredString(type, "kind"))
                {
                    case "SCALAR":
                        AppendScalar(ref sb, type, name, includeDescriptions);
                        break;
                    case "OBJECT":
                        AppendObject(ref sb, type, name, includeDescriptions, "type ");
                        break;
                    case "INTERFACE":
                        AppendObject(ref sb, type, name, includeDescriptions, "interface ");
                        break;
                    case "UNION":
                        AppendUnion(ref sb, type, name, includeDescriptions);
                        break;
                    case "ENUM":
                        AppendEnum(ref sb, type, name, includeDescriptions);
                        break;
                    case "INPUT_OBJECT":
                        AppendInputObject(ref sb, type, name, includeDescriptions);
                        break;
                }
            }

            if (sb.Length > 0)
                sb.Append('\n');

            return sb.ToString();
        }
        finally
        {
            sb.Dispose();
        }
    }

    private static JsonElement GetSchema(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("The introspection payload root must be a JSON object.");

        if (root.TryGetProperty("data", out JsonElement data) && data.ValueKind == JsonValueKind.Object &&
            data.TryGetProperty("__schema", out JsonElement schemaFromData))
        {
            return schemaFromData;
        }

        if (root.TryGetProperty("__schema", out JsonElement schema))
            return schema;

        if (root.TryGetProperty("types", out _))
            return root;

        throw new InvalidOperationException("Unable to locate the GraphQL introspection schema payload.");
    }

    private static void AppendSchemaDefinition(ref PooledStringBuilder sb, JsonElement schema)
    {
        string? queryType = GetNestedName(schema, "queryType");
        string? mutationType = GetNestedName(schema, "mutationType");
        string? subscriptionType = GetNestedName(schema, "subscriptionType");

        if (queryType is null && mutationType is null && subscriptionType is null)
            return;

        bool useShorthand =
            queryType is "Query" &&
            (mutationType is null || mutationType == "Mutation") &&
            subscriptionType is null;

        if (useShorthand)
            return;

        sb.AppendLine("schema {");

        if (queryType is not null)
        {
            sb.Append("  query: ");
            sb.AppendLine(queryType);
        }

        if (mutationType is not null)
        {
            sb.Append("  mutation: ");
            sb.AppendLine(mutationType);
        }

        if (subscriptionType is not null)
        {
            sb.Append("  subscription: ");
            sb.AppendLine(subscriptionType);
        }

        sb.Append('}');
    }

    private static void AppendDirective(ref PooledStringBuilder sb, JsonElement directive, bool includeDescriptions)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, directive, includeDescriptions);

        string name = GetRequiredString(directive, "name");
        sb.Append("directive @");
        sb.Append(name);

        if (TryGetArray(directive, "args", out JsonElement args) && args.GetArrayLength() > 0)
        {
            sb.Append('(');
            AppendInputValues(ref sb, args.EnumerateArray());
            sb.Append(')');
        }

        if (GetOptionalBoolean(directive, "isRepeatable") == true)
            sb.Append(" repeatable");

        if (TryGetArray(directive, "locations", out JsonElement locations) && locations.GetArrayLength() > 0)
        {
            sb.Append(" on ");
            bool first = true;
            foreach (JsonElement location in locations.EnumerateArray())
            {
                string? value = location.GetString();
                if (string.IsNullOrWhiteSpace(value))
                    continue;
                if (!first)
                    sb.Append(" | ");
                sb.Append(value);
                first = false;
            }
        }
    }

    private static void AppendScalar(ref PooledStringBuilder sb, JsonElement type, string name, bool includeDescriptions)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, type, includeDescriptions);

        sb.Append("scalar ");
        sb.Append(name);

        string? specifiedByUrl = GetOptionalString(type, "specifiedByURL");

        if (!string.IsNullOrWhiteSpace(specifiedByUrl))
        {
            sb.Append(" @specifiedBy(url: ");
            AppendGraphQlString(ref sb, specifiedByUrl);
            sb.Append(')');
        }
    }

    private static void AppendObject(ref PooledStringBuilder sb, JsonElement type, string name, bool includeDescriptions, string keyword)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, type, includeDescriptions);

        sb.Append(keyword);
        sb.Append(name);

        if (TryGetArray(type, "interfaces", out JsonElement interfaces))
            AppendTypeNames(ref sb, interfaces, " implements ", " & ", distinct: true);

        sb.AppendLine(" {");

        if (TryGetArray(type, "fields", out JsonElement fields))
        {
            foreach (JsonElement field in fields.EnumerateArray())
            {
                AppendDescription(ref sb, field, includeDescriptions, 1);
                sb.Append("  ");
                AppendField(ref sb, field);
                sb.AppendLine();
            }
        }

        sb.Append('}');
    }

    private static void AppendUnion(ref PooledStringBuilder sb, JsonElement type, string name, bool includeDescriptions)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, type, includeDescriptions);

        sb.Append("union ");
        sb.Append(name);

        if (TryGetArray(type, "possibleTypes", out JsonElement possibleTypes))
            AppendTypeNames(ref sb, possibleTypes, " = ", " | ", distinct: false);
    }

    private static void AppendEnum(ref PooledStringBuilder sb, JsonElement type, string name, bool includeDescriptions)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, type, includeDescriptions);

        sb.Append("enum ");
        sb.Append(name);
        sb.AppendLine(" {");

        if (TryGetArray(type, "enumValues", out JsonElement enumValues))
        {
            foreach (JsonElement enumValue in enumValues.EnumerateArray())
            {
                AppendDescription(ref sb, enumValue, includeDescriptions, 1);

                sb.Append("  ");
                sb.Append(GetRequiredString(enumValue, "name"));
                AppendDeprecatedDirective(ref sb, enumValue);
                sb.AppendLine();
            }
        }

        sb.Append('}');
    }

    private static void AppendInputObject(ref PooledStringBuilder sb, JsonElement type, string name, bool includeDescriptions)
    {
        if (sb.Length > 0)
            sb.Append("\n\n");

        AppendDescription(ref sb, type, includeDescriptions);

        sb.Append("input ");
        sb.Append(name);

        if (GetOptionalBoolean(type, "isOneOf") == true)
            sb.Append(" @oneOf");

        sb.AppendLine(" {");

        if (TryGetArray(type, "inputFields", out JsonElement inputFields))
        {
            foreach (JsonElement inputField in inputFields.EnumerateArray())
            {
                AppendDescription(ref sb, inputField, includeDescriptions, 1);
                sb.Append("  ");
                AppendInputValue(ref sb, inputField);
                sb.AppendLine();
            }
        }

        sb.Append('}');
    }

    private static void AppendField(ref PooledStringBuilder sb, JsonElement field)
    {
        string name = GetRequiredString(field, "name");
        sb.Append(name);

        if (TryGetArray(field, "args", out JsonElement args) && args.GetArrayLength() > 0)
        {
            sb.Append('(');
            AppendInputValues(ref sb, args.EnumerateArray());
            sb.Append(')');
        }

        sb.Append(": ");
        AppendTypeReference(ref sb, field.GetProperty("type"));
        AppendDeprecatedDirective(ref sb, field);
    }

    private static void AppendInputValue(ref PooledStringBuilder sb, JsonElement inputValue)
    {
        sb.Append(GetRequiredString(inputValue, "name"));
        sb.Append(": ");
        AppendTypeReference(ref sb, inputValue.GetProperty("type"));

        string? defaultValue = GetOptionalString(inputValue, "defaultValue");
        if (!string.IsNullOrWhiteSpace(defaultValue))
        {
            sb.Append(" = ");
            sb.Append(defaultValue);
        }

        AppendDeprecatedDirective(ref sb, inputValue);
    }

    private static void AppendInputValues(ref PooledStringBuilder sb, JsonElement.ArrayEnumerator inputValues)
    {
        bool first = true;
        foreach (JsonElement inputValue in inputValues)
        {
            if (!first)
                sb.Append(", ");
            first = false;
            AppendInputValue(ref sb, inputValue);
        }
    }

    private static void AppendTypeNames(ref PooledStringBuilder sb, JsonElement types, string prefix, string separator, bool distinct)
    {
        HashSet<string>? seen = distinct && types.GetArrayLength() > 1 ? new HashSet<string>(StringComparer.Ordinal) : null;
        bool first = true;
        foreach (JsonElement type in types.EnumerateArray())
        {
            string? name = GetTypeReferenceName(type);
            if (string.IsNullOrWhiteSpace(name) || (seen is not null && !seen.Add(name)))
                continue;

            sb.Append(first ? prefix : separator);
            sb.Append(name);
            first = false;
        }
    }

    private static void AppendDeprecatedDirective(ref PooledStringBuilder sb, JsonElement element)
    {
        if (GetOptionalBoolean(element, "isDeprecated") != true)
            return;

        string? reason = GetOptionalString(element, "deprecationReason");

        if (reason.IsNullOrWhiteSpace() || reason == "No longer supported")
        {
            sb.Append(" @deprecated");
            return;
        }

        sb.Append(" @deprecated(reason: ");
        AppendGraphQlString(ref sb, reason);
        sb.Append(')');
    }

    private static void AppendTypeReference(ref PooledStringBuilder sb, JsonElement typeRef)
    {
        if (typeRef.ValueKind != JsonValueKind.Object || !typeRef.TryGetProperty("kind"u8, out JsonElement kind) || kind.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException("The introspection payload was missing the required string property 'kind'.");

        if (kind.ValueEquals("NON_NULL"u8))
        {
            AppendTypeReference(ref sb, typeRef.GetProperty("ofType"u8));
            sb.Append('!');
        }
        else if (kind.ValueEquals("LIST"u8))
        {
            sb.Append('[');
            AppendTypeReference(ref sb, typeRef.GetProperty("ofType"u8));
            sb.Append(']');
        }
        else
            sb.Append(GetTypeReferenceName(typeRef) ?? throw new InvalidOperationException("The GraphQL type reference did not contain a name."));
    }

    private static string? GetTypeReferenceName(JsonElement typeRef)
    {
        if (typeRef.ValueKind != JsonValueKind.Object)
            return null;

        if (typeRef.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String)
            return name.GetString();

        if (typeRef.TryGetProperty("ofType", out JsonElement ofType))
            return GetTypeReferenceName(ofType);

        return null;
    }

    private static void AppendDescription(ref PooledStringBuilder sb, JsonElement element, bool includeDescriptions, int indentLevel = 0)
    {
        if (!includeDescriptions)
            return;

        string? description = GetOptionalString(element, "description");
        if (string.IsNullOrWhiteSpace(description))
            return;

        string indent = indentLevel == 0 ? string.Empty : "  ";
        sb.Append(indent);
        sb.AppendLine("\"\"\"");

        ReadOnlySpan<char> remaining = description;
        while (true)
        {
            sb.Append(indent);
            int split = remaining.IndexOfAny('\r', '\n');
            ReadOnlySpan<char> line = split < 0 ? remaining : remaining[..split];
            int quote;
            while ((quote = line.IndexOf("\"\"\"")) >= 0)
            {
                sb.Append(line[..quote]);
                sb.Append("\\\"\"\"");
                line = line[(quote + 3)..];
            }

            sb.Append(line);
            sb.AppendLine();
            if (split < 0)
                break;
            remaining = remaining[(split + (remaining[split..].StartsWith("\r\n") ? 2 : 1))..];
        }

        sb.Append(indent);
        sb.AppendLine("\"\"\"");
    }

    private static void AppendGraphQlString(ref PooledStringBuilder sb, string value)
    {
        sb.Append('"');
        sb.Append(JavaScriptEncoder.Default.Encode(value));
        sb.Append('"');
    }

    private static bool ShouldSkipDirective(JsonElement directive)
    {
        string? name = GetOptionalString(directive, "name");

        return name is "skip" or "include" or "deprecated" or "specifiedBy" or "oneOf";
    }

    private static bool TryGetArray(JsonElement element, string propertyName, out JsonElement array)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out array) &&
            array.ValueKind == JsonValueKind.Array)
        {
            return true;
        }

        array = default;
        return false;
    }

    private static string GetRequiredString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString()!;
        }

        throw new InvalidOperationException($"The introspection payload was missing the required string property '{propertyName}'.");
    }

    private static string? GetOptionalString(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out JsonElement value) &&
            value.ValueKind == JsonValueKind.String)
        {
            return value.GetString();
        }

        return null;
    }

    private static bool? GetOptionalBoolean(JsonElement element, string propertyName)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(propertyName, out JsonElement value))
            return null;

        return value.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    private static string? GetNestedName(JsonElement element, string propertyName)
    {
        if (element.ValueKind == JsonValueKind.Object &&
            element.TryGetProperty(propertyName, out JsonElement nested) &&
            nested.ValueKind == JsonValueKind.Object)
        {
            return GetOptionalString(nested, "name");
        }

        return null;
    }
}
