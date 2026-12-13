namespace Dahlke.TwinCAT.Ads;

/// <summary>
/// The one rule by which <see cref="IAdsConnection.GetEnumMembersAsync"/> finds a PLC type by name,
/// shared by the real connection and the simulated one so the two cannot drift.
/// </summary>
/// <remarks>
/// <para>
/// A type declared in a library that is referenced with a namespace (a placeholder with
/// <c>&lt;Namespace&gt;deaBasics&lt;/Namespace&gt;</c>, or a library marked <c>qualified_only</c>) is
/// uploaded by the PLC under its QUALIFIED name: the data type entry is
/// <c>deaBasics.deaReturnType</c>, and Beckhoff's <c>IDataType.Name</c> carries that entry name as it
/// came, although its documentation says "without namespace". Whether a program publishes the bare
/// or the qualified name therefore depends on how it references the library, not on the type; a
/// caller that names the type the way its source declares it (<c>deaReturnType</c>) must find it
/// either way. Seen on a production PLC on 2026-12-12: every alarm acknowledgement failed with
/// <c>Data type 'deaReturnType' was not found</c> before the acknowledging method was ever called.
/// </para>
/// <para>
/// The rule: a type whose name equals <c>typeName</c> wins. Otherwise a type whose name ends in
/// <c>.</c> + <c>typeName</c> is taken when it is the only one; two such types in different
/// namespaces are ambiguous and throw, naming both, rather than picking one silently. A
/// <c>typeName</c> that is itself qualified is matched exactly (and, as a suffix, within a deeper
/// qualification). Comparison is case-insensitive throughout, as IEC identifiers are.
/// </para>
/// </remarks>
internal static class EnumTypeNames
{
    /// <summary>
    /// Finds the one candidate whose name is <paramref name="typeName"/>, bare or behind a namespace.
    /// </summary>
    /// <returns><see langword="true"/> with the match in <paramref name="found"/>; <see langword="false"/> when no candidate has that name.</returns>
    /// <exception cref="InvalidOperationException">
    /// No candidate has exactly that name and several carry it behind different namespaces.
    /// </exception>
    public static bool TryFind<T>(
        IEnumerable<T> candidates, Func<T, string?> nameOf, string typeName, string plcId, out T found)
    {
        var hasExact = false;
        T exact = default!;
        List<(T Item, string Name)>? qualified = null;
        var suffix = "." + typeName;

        foreach (var candidate in candidates)
        {
            var name = nameOf(candidate);
            if (name is null)
                continue;

            if (string.Equals(name, typeName, StringComparison.OrdinalIgnoreCase))
            {
                if (!hasExact)
                    (exact, hasExact) = (candidate, true);
                continue;
            }

            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
                (qualified ??= []).Add((candidate, name));
        }

        if (hasExact)
        {
            found = exact;
            return true;
        }

        if (qualified is null)
        {
            found = default!;
            return false;
        }

        if (qualified.Count == 1)
        {
            found = qualified[0].Item;
            return true;
        }

        throw new InvalidOperationException(
            $"Data type '{typeName}' on PLC '{plcId}' is ambiguous: it exists as " +
            string.Join(", ", qualified.Select(q => $"'{q.Name}'")) +
            ". Name it with its namespace.");
    }
}
