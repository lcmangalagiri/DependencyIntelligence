namespace DependencyIntelligence.RiskEngine.ApiSurface;

/// <summary>
/// Replaces the directly declared base types and interfaces ("B:" and "I:" entries) with the full set of supertypes each
/// type inherits from, following the chain through types that are part of the same package.
///
/// A class that declared an interface directly and later inherits the same interface through a parent has not lost
/// anything, and comparing only the direct declarations would call that a breaking change. Supertypes that live in
/// other packages cannot be expanded and stay as declared. Generic arguments are dropped from supertype names, so
/// changing only a type argument of a base class is not reported.
/// </summary>
public static class SupertypeClosure
{
    public static void Apply(HashSet<string> surface)
    {
        var known = surface.Where(s => s.StartsWith("T:", StringComparison.Ordinal))
            .Select(s => TypeNameOf(s))
            .ToHashSet(StringComparer.Ordinal);

        var direct = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var entry in surface.Where(s => s.StartsWith("B:", StringComparison.Ordinal) || s.StartsWith("I:", StringComparison.Ordinal)).ToList())
        {
            var body = entry[2..];
            var split = body.IndexOf(':');
            if (split <= 0) continue;

            var type = body[..split];
            if (!direct.TryGetValue(type, out var supers))
                direct[type] = supers = new HashSet<string>(StringComparer.Ordinal);
            supers.Add(StripGenerics(body[(split + 1)..]));

            surface.Remove(entry);
        }

        foreach (var (type, supers) in direct)
        {
            var closure = new HashSet<string>(StringComparer.Ordinal);
            var pending = new Stack<string>(supers);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (!closure.Add(current)) continue;

                // Only types from this package have known parents to follow
                if (known.Contains(current) && direct.TryGetValue(current, out var parents))
                {
                    foreach (var parent in parents)
                        pending.Push(parent);
                }
            }

            foreach (var super in closure)
                surface.Add($"S:{type}:{super}");
        }
    }

    private static string TypeNameOf(string typeEntry)
    {
        // "T:Ns.Type:class" -> "Ns.Type"
        var body = typeEntry[2..];
        var last = body.LastIndexOf(':');
        return last > 0 ? body[..last] : body;
    }

    private static string StripGenerics(string name)
    {
        var open = name.IndexOf('<');
        return open > 0 ? name[..open] : name;
    }
}
