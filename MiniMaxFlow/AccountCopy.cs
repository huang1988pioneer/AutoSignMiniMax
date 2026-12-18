using System.Text.RegularExpressions;

namespace MiniMaxFlow;

internal static class AccountCopy
{
    internal static string Format(string? alias, string? custom)
    {
        if (!string.IsNullOrWhiteSpace(custom)) return custom.Trim().Replace('＠', '@');
        var name = alias?.Trim().Replace('＠', '@') ?? string.Empty;
        // Gmail usernames contain only letters, numbers and dots. Keep provider
        // markers such as _outlook and existing addresses intact.
        return Regex.IsMatch(name, @"^[A-Za-z0-9.]+$") ? name + "@gmail.com" : name;
    }
}
