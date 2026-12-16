using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using Numos.CoreSim.State.Advanced;

namespace Numos.Tests;

/// <summary>
///     Computes the combined schema fingerprint of every generated state type in a set of assemblies.
/// </summary>
internal static class SchemaFingerprints
{
    /// <summary>
    ///     Combines the fingerprints of the state types in <paramref name="assemblies" />. Type names stay out, so
    ///     renaming a type without touching its fields keeps the value.
    /// </summary>
    /// <returns>The combined value and each type with its fingerprint, ordered by fingerprint.</returns>
    public static (ulong Combined, (Type Type, ulong Fingerprint)[] Types) Combine(params Assembly[] assemblies)
    {
        (Type Type, ulong Fingerprint)[] types = assemblies
            .SelectMany(static assembly => assembly.GetTypes())
            .Where(static type => typeof(INumosStateSchema).IsAssignableFrom(type) && !type.IsInterface)
            .Select(static type => (Type: type, Fingerprint: GeneratedFingerprint(type)))
            .OrderBy(static entry => entry.Fingerprint)
            .ThenBy(static entry => entry.Type.FullName, StringComparer.Ordinal)
            .ToArray();

        ulong combined = 14695981039346656037;
        Span<byte> bytes = stackalloc byte[8];
        foreach (var entry in types)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes, entry.Fingerprint);
            foreach (byte value in bytes)
            {
                combined ^= value;
                combined *= 1099511628211;
            }
        }

        return (combined, types);
    }

    /// <summary>
    ///     Writes each type's fingerprint to the test output, ordered by type name.
    /// </summary>
    public static void Print((Type Type, ulong Fingerprint)[] types)
    {
        foreach (var entry in types.OrderBy(static entry => entry.Type.FullName, StringComparer.Ordinal))
            TestContext.Out.WriteLine($"0x{entry.Fingerprint:X16}  {entry.Type.FullName}");
    }

    /// <summary>
    ///     Reads the full fingerprint of a type, and does not run a constructor. The full fingerprint includes the
    ///     nested types from a different assembly, and the generated constant does not.
    /// </summary>
    public static ulong GeneratedFingerprint(Type type)
    {
        var field = type.GetField("__numosSchemaFingerprint", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.That(field, Is.Not.Null, $"{type.FullName} implements INumosStateSchema without the generated constant.");

        ulong fingerprint = ((INumosStateSchema)RuntimeHelpers.GetUninitializedObject(type)).SchemaFingerprint;
        if (type.GetInterfaces().Any(candidate =>
                candidate.IsGenericType &&
                candidate.GetGenericTypeDefinition() == typeof(INumosState<>) &&
                candidate.GetGenericArguments()[0] == type))
        {
            ulong fromType = (ulong)typeof(NumosState).GetMethod(nameof(NumosState.SchemaFingerprint))!
                .MakeGenericMethod(type)
                .Invoke(null, null)!;

            Assert.That(fromType, Is.EqualTo(fingerprint), $"{type.FullName}: the static and instance fingerprints differ.");
        }

        return fingerprint;
    }
}