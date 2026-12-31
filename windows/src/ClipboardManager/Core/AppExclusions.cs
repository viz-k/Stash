using System;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ClipboardManager.Core;

internal sealed class AppExclusions
{
    static readonly char[] Invalid=Path.GetInvalidFileNameChars();
    static readonly StringComparer Comparison=StringComparer.OrdinalIgnoreCase;
    internal static readonly AppExclusions Defaults=new(["1Password","Bitwarden","KeePass","KeePassXC"]);
    readonly FrozenSet<string> names;
    AppExclusions(IEnumerable<string> values) => names=values.ToFrozenSet(Comparison);
    internal IEnumerable<string> Names => names.Order(Comparison);
    internal bool Blocks(string source) => string.IsNullOrWhiteSpace(source) || names.Contains(source)
        || (source.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) && names.Contains(source[..^4]));

    internal static string? Normalize(string input)
    {
        string value=input.Trim();
        if(value.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) value=value[..^4];
        if(value.Length is 0 or >255 || value.IndexOfAny(Invalid)>=0 || value.EndsWith('.') ||
            value!=value.Trim() || value.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)) return null;
        return value;
    }

    internal AppExclusions Add(string name) =>
        new(names.Append(Normalize(name) ?? throw new ArgumentException("Invalid process name.")));
    internal AppExclusions Remove(string name) => new(names.Where(n=>!Comparison.Equals(n,name)));
    internal AppExclusions IncludeDefaults() => new(names.Concat(Defaults.names));
    internal string Serialize() => string.Join('\n',Names);

    internal static AppExclusions Load(string? stored)
    {
        if(stored==null) return Defaults;
        if(stored.Length==0) return new([]);
        var values=stored.Split('\n');
        if(values.Any(name=>Normalize(name)!=name)) throw new InvalidDataException("Invalid app exclusions.");
        return new(values);
    }
}
