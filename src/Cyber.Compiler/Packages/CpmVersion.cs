using System.Globalization;
using System.Numerics;
using System.Text.RegularExpressions;

namespace Cyber.Compiler.Packages;

internal sealed record CpmVersion(BigInteger Major, BigInteger Minor, BigInteger Patch, string Pre,
	string Build) : IComparable<CpmVersion> {
    private static readonly Regex Pattern = new(@"\A(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?\z", RegexOptions.CultureInvariant);
	public static CpmVersion Parse(string value) {
		if (value is null || value.Length > 256) throw new InvalidDataException("Invalid SemVer length.");
		var m = Pattern.Match(value);
		if (!m.Success || m.Groups[4].Value.Split('.').Any(s => s.Length > 1 && s[0] == '0' &&
			s.All(char.IsAsciiDigit)))
			throw new InvalidDataException($"Invalid SemVer: '{value}'.");
		return new(BigInteger.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
			BigInteger.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture), BigInteger.Parse(m.Groups[3].Value,
			CultureInfo.InvariantCulture), m.Groups[4].Value, m.Groups[5].Value);
	}
	public int CompareTo(CpmVersion? other) {
		if (other is null) return 1;
		int c = Major.CompareTo(other.Major);
		if (c != 0) return c;
		c = Minor.CompareTo(other.Minor);
		if (c != 0) return c;
		c = Patch.CompareTo(other.Patch);
		if (c != 0) return c;
		if (Pre == other.Pre) return 0;
		if (Pre.Length == 0) return 1;
		if (other.Pre.Length == 0) return -1;
		var a = Pre.Split('.');
		var b = other.Pre.Split('.');
		for (int i = 0; i < Math.Min(a.Length, b.Length); i++) {
			bool an = a[i].All(char.IsAsciiDigit), bn = b[i].All(char.IsAsciiDigit);
			c = an && bn ? BigInteger.Parse(a[i], CultureInfo.InvariantCulture).CompareTo(BigInteger.Parse(b[i],
				CultureInfo.InvariantCulture)) : an != bn ? (an ? -1 : 1) : string.CompareOrdinal(a[i], b[i]);
			if (c != 0) return c;
		}
		return a.Length.CompareTo(b.Length);
	}
	public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}") + (Pre.Length == 0 ? "" : "-" + Pre) + (Build.Length == 0 ? "" : "+" + Build);
}

internal sealed class CpmRange {
	private static readonly string[] Operators = [">=", "<=", ">", "<", "=", "^", "~"];
	private readonly List<(string Op, CpmVersion Version)> _tests = [];
	private readonly List<CpmVersion> _prereleases = [];
	public CpmRange(string expression) {
		if (string.IsNullOrWhiteSpace(expression) ||
			expression.Length > 1024) throw new InvalidDataException("Empty version range.");
		foreach (var token in expression.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)) {
			if (token == "*") continue;
			if (token.EndsWith(".*", StringComparison.Ordinal)) {
				var parts = token.Split('.');
				if (parts.Length is not (2 or 3)) throw new InvalidDataException($"Invalid wildcard: {token}");
				var v = CpmVersion.Parse(parts.Length == 2 ? parts[0] + ".0.0" : parts[0] + "." + parts[1] + ".0");
				_tests.Add((">=", v));
				_tests.Add(("<", parts.Length == 2 ? Upper(v.Major + 1, 0, 0) : Upper(v.Major, v.Minor + 1, 0)));
				continue;
			}
			var op = Operators.FirstOrDefault(o => token.StartsWith(o, StringComparison.Ordinal)) ?? "";
			var version = CpmVersion.Parse(token[op.Length..]);
			if (version.Pre.Length != 0) _prereleases.Add(version);
			if (op is "^" or "~") {
				_tests.Add((">=", version));
				_tests.Add(("<", op == "~" ? Upper(version.Major, version.Minor + 1,
					0) : version.Major != 0 ? Upper(version.Major + 1, 0, 0) : version.Minor != 0 ? Upper(0,
					version.Minor + 1, 0) : Upper(0, 0, version.Patch + 1)));
			} else _tests.Add((op, version));
		}
	}
	private static CpmVersion Upper(BigInteger a, BigInteger b, BigInteger c) => new(a, b, c, "", "");
	public bool Matches(CpmVersion v) => (v.Pre.Length == 0 || _prereleases.Any(p => p.Major == v.Major &&
		p.Minor == v.Minor && p.Patch == v.Patch)) && _tests.All(t => t.Op switch {
		">=" => v.CompareTo(t.Version) >= 0, "<=" => v.CompareTo(t.Version) <= 0, ">" => v.CompareTo(t.Version) > 0, "<" => v.CompareTo(t.Version) < 0,
		_ => v.CompareTo(t.Version) == 0 && v.Build == t.Version.Build
	});
}
