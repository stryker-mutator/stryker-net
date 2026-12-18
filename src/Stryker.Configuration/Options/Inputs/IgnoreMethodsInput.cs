using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Stryker.Abstractions.Options;

namespace Stryker.Configuration.Options.Inputs;

public class IgnoreMethodsInput : Input<IEnumerable<string>>
{
    private static readonly Regex ArgumentSuffix = new(@"^(?<method>.+)\[(?<index>\d+)\]$");

    public override IEnumerable<string> Default => Enumerable.Empty<string>();

    protected override string Description => @"Ignore mutations on method parameters. End a pattern with [n] to ignore only argument n (zero-based) of the call.";

    public IEnumerable<Regex> Validate() =>
        Patterns().Where(x => !ArgumentSuffix.IsMatch(x)).Select(ToRegex).ToList();

    public IEnumerable<IgnoredMethodArgument> ValidateArguments() =>
        Patterns()
            .Select(x => ArgumentSuffix.Match(x))
            .Where(m => m.Success)
            .Select(m => new IgnoredMethodArgument(ToRegex(m.Groups["method"].Value), int.Parse(m.Groups["index"].Value)))
            .ToList();

    private IEnumerable<string> Patterns() => (SuppliedInput ?? Default).Where(x => !string.IsNullOrEmpty(x));

    private static Regex ToRegex(string methodPattern) =>
        new("^(?:[^.]*\\.)*" + Regex.Escape(methodPattern).Replace("\\*", "[^.]*") + "(<[^>]*>)?$", RegexOptions.IgnoreCase);
}
