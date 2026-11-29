using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace Causyn.Engine;

internal static class ResourceIdRules
{
    internal static bool IsValid([NotNullWhen(true)] string? id) =>
        id is { Length: >= 1 and <= 64 } && Regex.IsMatch(id, @"\A[a-zA-Z][a-zA-Z0-9_-]{0,63}\z");
}
