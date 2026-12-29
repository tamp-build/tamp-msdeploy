namespace Tamp.MsDeploy;

/// <summary>
/// Writes values the way msdeploy.exe reads them.
/// </summary>
/// <remarks>
/// <para>
/// msdeploy ignores <c>argv</c>. It reads the raw command line, splits it at every space that is not between
/// quotes, and requires each piece to start with a dash. Quotes therefore belong around the value
/// (<c>-dest:iisApp='Default Web Site'</c>), never around the whole argument. Both <c>'</c> and <c>"</c> work,
/// and msdeploy removes them from the ends of the value.
/// </para>
/// <para>
/// The command line is written by .NET from <see cref="CommandPlan.Arguments"/>: the elements are joined with
/// one space, and an element that holds whitespace or a <c>"</c> is put in double quotes as a whole, which
/// msdeploy rejects. So a value with a space is quoted with <c>'</c>, and the argument is then handed over in
/// pieces, cut at its spaces (<see cref="ToElements"/>). .NET leaves every piece alone and puts the spaces
/// back. What cannot be written this way is refused.
/// </para>
/// </remarks>
internal static class MsDeployCommandLine
{
    /// <summary>
    /// Render a setting's value, in single quotes when it needs them. Throws when msdeploy could not be given
    /// the value unchanged. Messages name <paramref name="setting"/> and never contain the value.
    /// </summary>
    internal static string Value(string setting, string value, bool quoteCommas = false)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        RefuseUnwritable(setting, value);

        var quotes = value.Count(c => c == '\'');
        if (quotes % 2 != 0)
            throw Refused(setting, "contains an unpaired single quote ('), which msdeploy reads as the start of a quoted part that runs into the arguments after it");

        var needsQuotes = HasBare(' ', value) || (quoteCommas && HasBare(',', value));
        if (!needsQuotes) return value;
        if (quotes != 0)
            throw Refused(setting, "contains both a single quote (') and a space or comma outside quotes, so it cannot be put in single quotes");
        return $"'{value}'";
    }

    /// <summary>Render the text of an extra setting (<c>key=value</c>), quoting only the value.</summary>
    internal static string KeyValue(string setting, string keyEqualsValue)
    {
        var equals = keyEqualsValue.IndexOf('=');
        var key = equals < 0 ? keyEqualsValue : keyEqualsValue[..equals];
        var named = $"{setting} '{key}'";
        if (equals < 0) return Name(setting, keyEqualsValue);

        var value = keyEqualsValue[(equals + 1)..];
        // "a=1,b=c d" may be two settings or one: quoting it would silently pick "one".
        if (HasBare(' ', value) && HasBare(',', value))
            throw Refused(named, "contains a space and a comma. Add each setting with its own call, or put single quotes around the value if the comma is part of it");
        return $"{Name(setting, key)}={Value(named, value)}";
    }

    /// <summary>Check a name (provider kind, link extension, setting key), which msdeploy takes without quotes.</summary>
    internal static string Name(string setting, string name)
    {
        if (name.Any(c => char.IsWhiteSpace(c) || c is '\'' or '"'))
            throw Refused(setting, "contains whitespace or a quote, which no msdeploy name has");
        return name;
    }

    /// <summary>Cut one rendered argument at its spaces into <see cref="CommandPlan.Arguments"/> elements.</summary>
    internal static IEnumerable<string> ToElements(string argument)
    {
        var colon = argument.IndexOf(':');
        var flag = colon < 0 ? "An argument" : argument[..colon];
        RefuseUnwritable(flag, argument);
        if (HasBare(' ', argument))
            throw Refused(flag, "contains a space outside quotes, where msdeploy would end the argument");
        return argument.Split(' ');
    }

    private static void RefuseUnwritable(string setting, string value)
    {
        if (value.Contains('"'))
            throw Refused(setting, "contains a double quote (\"). .NET would escape it with a backslash, which msdeploy does not understand. If it is there to quote the value, leave it out: this package adds the quotes a value needs");
        if (value.Any(c => c != ' ' && char.IsWhiteSpace(c)))
            throw Refused(setting, "contains whitespace other than a plain space (a tab, a line break, a no-break space)");
        if (value.Contains("  ", StringComparison.Ordinal))
            throw Refused(setting, "contains two spaces in a row");
    }

    /// <summary>Whether <paramref name="wanted"/> occurs outside single quotes.</summary>
    private static bool HasBare(char wanted, string value)
    {
        var quoted = false;
        foreach (var c in value)
        {
            if (c == '\'') quoted = !quoted;
            else if (c == wanted && !quoted) return true;
        }
        return false;
    }

    private static InvalidOperationException Refused(string setting, string why) =>
        new($"{setting} {why}. It cannot be passed to msdeploy.exe.");
}
