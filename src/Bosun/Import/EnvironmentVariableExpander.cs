using System.Text;

namespace Bosun.Import;

/// <summary>
/// Expands <c>%NAME%</c> the way Windows' ExpandEnvironmentStrings does (bs-coy8.1): a defined name is
/// replaced, an undefined one is left as written. Used only for sources whose own tool expands the
/// same way (WinSCP: host name, user name and key file). The environment is a seam so tests never read
/// the real one.
/// </summary>
internal static class EnvironmentVariableExpander
{
    public static string Expand(string text, Func<string, string?> getVariable)
    {
        if (text.IndexOf('%') < 0)
        {
            return text;
        }

        var result = new StringBuilder(text.Length);
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '%')
            {
                var end = text.IndexOf('%', i + 1);
                if (end > i + 1)
                {
                    var value = getVariable(text.Substring(i + 1, end - i - 1));
                    if (value is not null)
                    {
                        result.Append(value);
                        i = end + 1;
                        continue;
                    }
                }
            }

            result.Append(text[i]);
            i++;
        }

        return result.ToString();
    }
}
