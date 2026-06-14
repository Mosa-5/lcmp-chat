namespace Lcmp.Core;

/// <summary>Parses "--key value" / "--flag" style arguments.</summary>
public static class CliArgs
{
    public static Dictionary<string, string> Parse(string[] argv)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < argv.Length; i++)
        {
            if (!argv[i].StartsWith("--")) continue;
            string key = argv[i][2..];
            if (i + 1 < argv.Length && !argv[i + 1].StartsWith("--"))
            {
                result[key] = argv[i + 1];
                i++;
            }
            else
            {
                result[key] = "true"; // bare flag
            }
        }
        return result;
    }
}
