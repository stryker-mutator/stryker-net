using System.Text.RegularExpressions;

namespace Stryker.Abstractions.Options;

/// <summary>
/// An ignore-methods pattern ending in [n]: only mutations inside argument n (zero-based) of a matching call are ignored.
/// </summary>
public sealed record IgnoredMethodArgument(Regex Method, int Index);
