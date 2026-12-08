using System.Buffers;
using System.Globalization;
using System.Text.Json;
using Numos.CoreSim.State;
using Numos.Workbench;

namespace Numos.Headless.Protocol;

/// <summary>
///     Converts state member values between JSON and the invariant text that <see cref="WorkbenchStateValues" />
///     parses.
/// </summary>
internal static class StateValueJson
{
    /// <summary>
    ///     Writes a scalar as its JSON value and other values as their summary text. A float that is not finite becomes
    ///     a string, as in all other parts of the protocol.
    /// </summary>
    internal static JsonElement From(WorkbenchStateMember member)
    {
        return Write(member.IsScalar ? member.Value : member.Text, member.Text);
    }

    /// <summary>
    ///     Writes a number or a flag as its JSON value. A float that is not finite becomes its invariant text.
    /// </summary>
    internal static JsonElement From(object value)
    {
        return Write(value, Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty);
    }

    private static JsonElement Write(object? value, string text)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            switch (value)
            {
                case null:
                    writer.WriteNullValue();
                    break;
                case bool flag:
                    writer.WriteBooleanValue(flag);
                    break;
                case float single when float.IsFinite(single):
                    writer.WriteNumberValue(single);
                    break;
                case double real when double.IsFinite(real):
                    writer.WriteNumberValue(real);
                    break;
                case ulong unsigned:
                    writer.WriteNumberValue(unsigned);
                    break;
                case byte or sbyte or short or ushort or int or uint or long:
                    writer.WriteNumberValue(Convert.ToInt64(value, CultureInfo.InvariantCulture));
                    break;
                default:
                    writer.WriteStringValue(text);
                    break;
            }
        }

        using var document = JsonDocument.Parse(buffer.WrittenMemory);
        return document.RootElement.Clone();
    }

    /// <summary>
    ///     Reads the scalar members of <paramref name="instance" /> as JSON values by declared member name.
    /// </summary>
    internal static IReadOnlyDictionary<string, JsonElement> Scalars(object instance, IReadOnlyList<AtmosStateMember> members)
    {
        var values = new Dictionary<string, JsonElement>(members.Count, StringComparer.Ordinal);
        foreach (var descriptor in members)
        {
            var member = WorkbenchStateValues.Read(descriptor, instance);
            if (member.IsScalar)
                values.Add(member.Name, From(member));
        }

        return values;
    }

    /// <summary>
    ///     Turns a JSON value into the invariant text that the session parses. A number keeps its exact digits, so a
    ///     float parses to the same value as the number in the JSON.
    /// </summary>
    /// <param name="value">The JSON value.</param>
    /// <param name="subject">The name of the value in the error message.</param>
    /// <returns>The text, or <see langword="null" /> for a JSON null.</returns>
    /// <exception cref="HeadlessRequestException">The value is an object or an array.</exception>
    internal static string? ToText(JsonElement value, string subject)
    {
        return value.ValueKind switch
        {
            JsonValueKind.Null => null,
            JsonValueKind.True => "true",
            JsonValueKind.False => "false",
            JsonValueKind.Number => value.GetRawText(),
            JsonValueKind.String => value.GetString(),
            _ => throw new HeadlessRequestException(
                "invalidRequest",
                $"{subject} must be a number, a boolean, a string, or null.")
        };
    }
}
