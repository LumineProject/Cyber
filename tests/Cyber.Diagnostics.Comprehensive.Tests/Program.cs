using System.Collections;
using System.Diagnostics;
using System.Reflection;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cyber.Compiler.Backends.Llvm;
using Cyber.Compiler.Compilation;
using Cyber.Compiler.Lowering;
using Cyber.Compiler.Project;
using Cyber.Compiler.Syntax;
using Lumine;

internal sealed class Scenario {
	public string Id { get; set; } = "";
	public string Category { get; set; } = "";
	public string Mode { get; set; } = "";
	public string Expected { get; set; } = "";
	public long? ExpectedValue { get; set; }
	public string? DiagnosticContains { get; set; }
	public string? WarningCode { get; set; }
	public string? ForbidWarningCode { get; set; }
	public string[] RequiredIr { get; set; } = [];
	public string[] RequiredTokenKinds { get; set; } = [];
	public string Description { get; set; } = "";
}

internal sealed class ScenarioResult {
	public string Id { get; set; } = "";
	public string Category { get; set; } = "";
	public string Mode { get; set; } = "";
	public string Expected { get; set; } = "";
	public bool Passed => Failures.Count == 0;
	public List<string> Failures { get; set; } = [];
	public List<string> Notes { get; set; } = [];
	public Dictionary<string, long> DurationsMs { get; set; } = new(StringComparer.Ordinal);
	public Dictionary<string, int> Counts { get; set; } = new(StringComparer.Ordinal);
	public Dictionary<string, string> Observations { get; set; } = new(StringComparer.Ordinal);
	public string Outcome => Failures.Count != 0 ? "FAIL" : Expected == "observe" ? "OBSERVE" : "PASS";
}

internal static class Program {
	private static readonly JsonSerializerOptions JsonOptions = new() {
		WriteIndented = true,
		PropertyNameCaseInsensitive = true
	};

	private static int Main(string[] args) {
		Console.OutputEncoding = Encoding.UTF8;
		string? output = Option(args, "--output");
		string? fixtures = Option(args, "--fixtures");
		if (string.IsNullOrWhiteSpace(output) || string.IsNullOrWhiteSpace(fixtures)) {
			Console.Error.WriteLine("Usage: Cyber.Diagnostics.Tests --output DIR --fixtures DIR [--filter TEXT] [--no-clang] [--in-process] [--timeout-seconds 90]");
			return 2;
		}

		output = Path.GetFullPath(output);
		fixtures = Path.GetFullPath(fixtures);
		var filter = Option(args, "--filter");
		var workerCase = Option(args, "--worker-case");
		var inProcess = args.Contains("--in-process", StringComparer.Ordinal);
		var timeoutSeconds = int.TryParse(Option(args, "--timeout-seconds"), NumberStyles.Integer,
			CultureInfo.InvariantCulture, out var timeoutValue) ? Math.Clamp(timeoutValue, 5, 900) : 90;
		var checkClang = !args.Contains("--no-clang", StringComparer.Ordinal);
		Directory.CreateDirectory(output);
		var started = DateTimeOffset.UtcNow;
		var suite = JsonSerializer.Deserialize<List<Scenario>>(
			File.ReadAllText(Path.Combine(fixtures, "cases.json"), Encoding.UTF8), JsonOptions)
			?? throw new InvalidDataException("Missing cases.json scenarios.");
		if (!string.IsNullOrWhiteSpace(filter))
			suite = suite.Where(s => s.Id.Contains(filter, StringComparison.OrdinalIgnoreCase)
				|| s.Category.Contains(filter, StringComparison.OrdinalIgnoreCase)).ToList();
		if (workerCase is not null) suite = suite.Where(s => s.Id == workerCase).ToList();

		// Reject a damaged fixture manifest instead of counting a blank case as
		// a test failure and silently omitting hundreds of intended scenarios.
		if (suite.Count == 0 || suite.Any(s => string.IsNullOrWhiteSpace(s.Id)
			|| string.IsNullOrWhiteSpace(s.Mode) || string.IsNullOrWhiteSpace(s.Expected)))
			throw new InvalidDataException("Invalid cases.json: no scenarios, blank ID, or missing mode/expected.");
		if (suite.GroupBy(s => s.Id, StringComparer.OrdinalIgnoreCase).Any(g => g.Count() > 1))
			throw new InvalidDataException("Scenario IDs must be unique (case-insensitive).");
		if (suite.Any(s => s.Id.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0
			|| s.Id.Contains("..", StringComparison.Ordinal) || s.Id.Contains('/') || s.Id.Contains('\\')))
			throw new InvalidDataException("Unsafe scenario ID in cases.json.");
		var results = new List<ScenarioResult>();
		ProcessResult clangVersion = new(-1, "", "");
		var clangAvailable = checkClang && TryRunProcess("clang", ["--version"], 10000, out clangVersion)
			&& clangVersion.ExitCode == 0;
		var environment = new {
			startedUtc = started,
			os = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
			architecture = System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture.ToString(),
			framework = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
			runtimeVersion = Environment.Version.ToString(),
			cpuCount = Environment.ProcessorCount,
			clangAvailable,
			clangVersion = clangAvailable ? clangVersion.Stdout.Split('\n')[0].Trim() : "unavailable",
			arguments = args,
			scenarioCount = suite.Count
		};
		if (workerCase is null) {
			WriteJson(Path.Combine(output, "environment.json"), environment);
			WriteJson(Path.Combine(output, "scenarios.json"), suite);
		}

		foreach (var test in suite) {
			var result = new ScenarioResult {
				Id = test.Id, Category = test.Category, Mode = test.Mode, Expected = test.Expected
			};
			var work = Path.Combine(output, "cases", test.Id);
			Directory.CreateDirectory(work);
			Console.Write($"[{results.Count + 1}/{suite.Count}] {test.Id} ... ");
			var timer = Stopwatch.StartNew();
			try {
				if (workerCase is null && !inProcess)
					result = RunIsolated(test, output, fixtures, clangAvailable, timeoutSeconds);
				else
					RunScenario(fixtures, work, test, result, clangAvailable);
			} catch (Exception ex) {
				result.Failures.Add($"UNHANDLED {ex.GetType().Name}: {ex.Message}");
				Write(Path.Combine(work, "exception.txt"), ex.ToString());
			}
			timer.Stop();
			result.DurationsMs["total"] = timer.ElapsedMilliseconds;
			WriteJson(Path.Combine(work, "result.json"), result);
			results.Add(result);
			Console.WriteLine(result.Outcome);
		}

		if (workerCase is not null)
			return results.Count == 1 && results[0].Passed ? 0 : 1;

		try {
			SaveCoverage(output, results);
		} catch (Exception ex) {
			Write(Path.Combine(output, "coverage-export-error.txt"), ex.ToString());
		}
		var passed = results.Count(r => r.Outcome == "PASS");
		var observed = results.Count(r => r.Outcome == "OBSERVE");
		var failed = results.Count(r => r.Outcome == "FAIL");
		var finished = DateTimeOffset.UtcNow;
		WriteJson(Path.Combine(output, "report.json"), new {
			schemaVersion = 2, observed, failed, generatedUtc = finished, startedUtc = started,
			durationMs = (long)(finished - started).TotalMilliseconds,
			total = results.Count, passed, results
		});
		Write(Path.Combine(output, "report.md"), BuildReport(results, started, finished));
		Write(Path.Combine(output, "report.csv"), BuildCsv(results));
		try {
			SaveHashes(output);
		} catch (Exception ex) {
			Write(Path.Combine(output, "hash-export-error.txt"), ex.ToString());
		}
		Console.WriteLine($"Cyber diagnostics: {passed}/{results.Count} scenarios passed; report: {output}");
		return failed == 0 ? 0 : 1;
	}

	private static ScenarioResult RunIsolated(Scenario test, string output, string fixtures, bool clangAvailable,
		int timeoutSeconds) {
		var work = Path.Combine(output, "cases", test.Id);
		Directory.CreateDirectory(work);
		var args = new List<string> {
			typeof(Program).Assembly.Location, "--worker-case", test.Id,
			"--output", output, "--fixtures", fixtures, "--in-process"
		};
		if (!clangAvailable) args.Add("--no-clang");
		if (!TryRunProcess("dotnet", args, checked(timeoutSeconds * 1000), out var process)) {
			return new ScenarioResult { Id = test.Id, Category = test.Category, Mode = test.Mode,
				Expected = test.Expected, Failures = ["Could not start isolated dotnet worker."] };
		}
		Write(Path.Combine(work, "worker.stdout.txt"), process.Stdout);
		Write(Path.Combine(work, "worker.stderr.txt"), process.Stderr);
		WriteJson(Path.Combine(work, "worker-process.json"), new { process.ExitCode, timeoutSeconds });
		var resultPath = Path.Combine(work, "result.json");
		if (File.Exists(resultPath)) {
			try {
				var loaded = JsonSerializer.Deserialize<ScenarioResult>(File.ReadAllText(resultPath), JsonOptions);
				if (loaded is not null) {
					if (process.ExitCode == 124)
						loaded.Failures.Add("Isolated worker timed out.");
					else if (process.ExitCode != 0 && loaded.Passed)
						loaded.Failures.Add("Isolated worker exited unexpectedly: " + process.ExitCode);
					return loaded;
				}
			} catch (Exception ex) {
				Write(Path.Combine(work, "result-read-error.txt"), ex.ToString());
			}
		}
		return new ScenarioResult { Id = test.Id, Category = test.Category, Mode = test.Mode,
			Expected = test.Expected,
			Failures = ["Isolated worker did not produce a readable result.json; exit=" + process.ExitCode] };
	}

	private sealed record FlatAstNode(int Id, int? ParentId, string Relation, string Kind,
		int Start, int Length, Dictionary<string, string?> Scalars);

	private static List<FlatAstNode> FlattenAst(AstNode root) {
		var nodes = new List<FlatAstNode>();
		void Visit(AstNode node, int? parent, string relation, int depth) {
			if (depth > 256 || nodes.Count >= 100000) return;
			var id = nodes.Count;
			var properties = node.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance);
			var scalars = new Dictionary<string, string?>(StringComparer.Ordinal);
			var descendants = new List<(AstNode Node, string Relation)>();
			foreach (var property in properties) {
				if (property.Name is "Span" or "Diagnostics" || property.GetIndexParameters().Length != 0) continue;
				object? value;
				try {
					value = property.GetValue(node);
				} catch (Exception ex) {
					scalars[property.Name] = "GET_ERROR:" + ex.GetType().Name;
					continue;
				}
				if (value is AstNode child) descendants.Add((child, property.Name));
				else if (value is IEnumerable enumerable && value is not string) {
					var i = 0;
					foreach (var item in enumerable) {
						if (item is AstNode descendant) descendants.Add((descendant, property.Name + "[" + i + "]"));
						else if (item is not null && i < 100) {
							var representation = Convert.ToString(item, CultureInfo.InvariantCulture) ?? "";
							scalars[property.Name + "[" + i + "]"] = representation.Length > 256
								? representation[..256] + "..." : representation;
						}
						i++;
						if (i > 100000) break;
					}
				} else if (value is null || value is string || value.GetType().IsPrimitive || value.GetType().IsEnum) {
					var text = Convert.ToString(value, CultureInfo.InvariantCulture);
					scalars[property.Name] = text is not null && text.Length > 512 ? text[..512] + "..." : text;
				}
			}
			nodes.Add(new FlatAstNode(id, parent, relation, node.GetType().Name,
				node.Span.Start, node.Span.Length, scalars));
			foreach (var (child, name) in descendants) Visit(child, id, name, depth + 1);
		}
		Visit(root, null, "root", 0);
		return nodes;
	}

	private static string ContextFor(SourceText text, int offset) {
		var line = text.GetLineIndex(offset);
		var (start, end) = text.GetLineBounds(line);
		return text.Text.Substring(start, Math.Min(end - start, 500));
	}

	private static void SaveCoverage(string output, List<ScenarioResult> results) {
		var tokens = new Dictionary<string, long>(StringComparer.Ordinal);
		var ast = new Dictionary<string, long>(StringComparer.Ordinal);
		var opcodes = new Dictionary<string, long>(StringComparer.Ordinal);
		var diagnostics = new SortedDictionary<string, (long Count, HashSet<string> Scenarios)>(StringComparer.Ordinal);
		foreach (var result in results) {
			var folder = Path.Combine(output, "cases", result.Id);
			void Accumulate(string path, Dictionary<string, long> destination) {
				if (!File.Exists(path)) return;
				try {
					using var document = JsonDocument.Parse(File.ReadAllText(path));
					foreach (var item in document.RootElement.EnumerateObject())
						destination[item.Name] = destination.GetValueOrDefault(item.Name) + item.Value.GetInt64();
				} catch (Exception ex) {
					result.Notes.Add("Coverage read error: " + ex.Message);
				}
			}
			Accumulate(Path.Combine(folder, "token-kinds.json"), tokens);
			Accumulate(Path.Combine(folder, "ast-kinds.json"), ast);
			foreach (var target in new[] { "lumine", "native" }) {
				Accumulate(Path.Combine(folder, target, "low-ir-opcodes.json"), opcodes);
				var diagPath = Path.Combine(folder, target, "compiler-diagnostics.json");
				if (!File.Exists(diagPath)) continue;
				try {
					using var parsed = JsonDocument.Parse(File.ReadAllText(diagPath));
					foreach (var diagnostic in parsed.RootElement.EnumerateArray()) {
						var code = diagnostic.TryGetProperty("Code",
							out var c) ? c.GetString() ?? "uncoded" : "uncoded";
						var severity = diagnostic.TryGetProperty("severity",
							out var sev) ? sev.GetString() ?? "unknown" : "unknown";
						var key = severity + "/" + code;
						if (!diagnostics.TryGetValue(key, out var item)) item = (0,
							new HashSet<string>(StringComparer.Ordinal));
						item.Count++;
						item.Scenarios.Add(result.Id);
						diagnostics[key] = item;
					}
				} catch (Exception ex) {
					result.Notes.Add("Diagnostics index error: " + ex.Message);
				}
			}
		}
		var opcodeUniverse = Enum.GetNames<CyberLowOp>();
		var missingOpcodes = opcodeUniverse.Except(opcodes.Keys).OrderBy(s => s, StringComparer.Ordinal).ToArray();
		WriteJson(Path.Combine(output, "diagnostic-catalog.json"), diagnostics.Select(item => new {
			key = item.Key, count = item.Value.Count, scenarios = item.Value.Scenarios.OrderBy(s => s, StringComparer.Ordinal).ToArray()
		}));
		WriteJson(Path.Combine(output, "review-queue.json"), results
			.Where(r => r.Outcome != "PASS" || r.Counts.GetValueOrDefault("syntaxErrors") > 0
				|| r.Counts.GetValueOrDefault("lexicalErrors") > 0)
			.Select(r => new { r.Id, r.Category, r.Outcome, r.Failures, r.Notes, r.Counts, r.Observations }));
		WriteJson(Path.Combine(output, "backend-parity.json"), results
			.Where(r => r.Mode == "both")
			.Select(r => new {
				r.Id, r.Category, r.Outcome,
				lumineCompile = r.Observations.GetValueOrDefault("lumine/compileSuccess", "no-result"),
				nativeCompile = r.Observations.GetValueOrDefault("native/compileSuccess", "no-result"),
				lumineReturn = r.Observations.GetValueOrDefault("lumine/return", "not-run"),
				lumineInstructions = r.Counts.GetValueOrDefault("lumine/instructions"),
				nativeInstructions = r.Counts.GetValueOrDefault("native/instructions"),
				note = "LLVM native execution is not compared here; only IR/object validation is available."
			}));
		var tokenUniverse = Enum.GetNames<SyntaxKind>();
		var astUniverse = typeof(AstNode).Assembly.GetTypes()
			.Where(t => typeof(AstNode).IsAssignableFrom(t) && !t.IsAbstract)
			.Select(t => t.Name).OrderBy(s => s, StringComparer.Ordinal).ToArray();
		var absentTokens = tokenUniverse.Except(tokens.Keys).OrderBy(s => s, StringComparer.Ordinal).ToArray();
		var absentAst = astUniverse.Except(ast.Keys).OrderBy(s => s, StringComparer.Ordinal).ToArray();
		WriteJson(Path.Combine(output, "syntax-coverage.json"), new {
			schemaVersion = 2, isSemanticCoverage = false,
			warning = "Observed construction counts only. Syntax hits are not proof of correctness or exhaustive semantics.",
			scenarios = results.Count, tokenUniverse = tokenUniverse.Length, tokenKindsSeen = tokens.Count,
			astUniverse = astUniverse.Length, astKindsSeen = ast.Count,
			opcodeUniverse = opcodeUniverse.Length, opcodesSeen = opcodes.Count,
			missingTokenKinds = absentTokens, missingAstKinds = absentAst, missingOpcodes,
			tokenHits = tokens, astHits = ast, opcodeHits = opcodes
		});
		var sb = new StringBuilder();
		sb.AppendLine("# Cyber syntax inventory (observed, not proven)").AppendLine();
		sb.AppendLine($"Token kinds hit: {tokens.Count}/{tokenUniverse.Length}; AST kinds hit: {ast.Count}/{astUniverse.Length}; Low IR opcodes: {opcodes.Count}/{opcodeUniverse.Length}.");
		sb.AppendLine("No coverage hit is an assertion of semantic correctness. Parser recovery nodes may count as hits.");
		sb.AppendLine().AppendLine("## Token kinds not observed").AppendLine();
		foreach (var token in absentTokens) sb.AppendLine("- " + token);
		sb.AppendLine().AppendLine("## AST kinds not observed").AppendLine();
		foreach (var kind in absentAst) sb.AppendLine("- " + kind);
		sb.AppendLine().AppendLine("## Low IR opcodes not observed").AppendLine();
		foreach (var op in missingOpcodes) sb.AppendLine("- " + op);
		Write(Path.Combine(output, "syntax-coverage.md"), sb.ToString());
	}

	private static void RunScenario(string fixturesRoot, string folder, Scenario test, ScenarioResult result,
		bool clangAvailable) {
		var fixtureDir = Path.Combine(fixturesRoot, test.Id);
		if (!Directory.Exists(fixtureDir))
			throw new DirectoryNotFoundException($"Fixture directory not found: {fixtureDir}");
		var sourceDir = Path.Combine(folder, "source");
		Directory.CreateDirectory(sourceDir);
		foreach (var sourceFile in Directory.EnumerateFiles(fixtureDir, "*.cyber", SearchOption.AllDirectories)) {
			var relative = Path.GetRelativePath(fixtureDir, sourceFile);
			var dest = Path.Combine(sourceDir, relative);
			Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
			File.Copy(sourceFile, dest, overwrite: true);
		}
		var sources = Directory.EnumerateFiles(sourceDir, "*.cyber", SearchOption.AllDirectories)
			.OrderBy(p => p, StringComparer.Ordinal).ToArray();
		if (sources.Length == 0) throw new InvalidDataException("Fixture has no Cyber sources.");

		if (test.Mode == "lex") {
			RunLexOnly(sources, sourceDir, folder, test, result);
			return;
		}

		var syntaxErrors = 0;
		var tokens = 0;
		var tokenCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var astCounts = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var parseTimer = Stopwatch.StartNew();
		foreach (var file in sources) {
			var relative = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
			var relativeKey = relative.Replace('/', '_');
			var tree = SyntaxTree.ParseFile(file);
			tokens += tree.Tokens.Count;
			syntaxErrors += tree.Diagnostics.Count;
			foreach (var token in tree.Tokens) {
				var kind = token.Kind.ToString();
				tokenCounts[kind] = tokenCounts.GetValueOrDefault(kind) + 1;
			}
			try {
				var astEntries = FlattenAst(tree.Root);
				foreach (var entry in astEntries) {
					var kind = entry.Kind;
					astCounts[kind] = astCounts.GetValueOrDefault(kind) + 1;
				}
				WriteJson(Path.Combine(folder, "ast", relativeKey + ".nodes.json"), astEntries);
			} catch (Exception ex) {
				Write(Path.Combine(folder, "ast", relativeKey + ".json-exception.txt"), ex.ToString());
				result.Failures.Add("AST structured export failed for " + relative);
			}
			WriteJson(Path.Combine(folder, "syntax", relativeKey + ".source-metadata.json"), new {
				relative, bytes = new FileInfo(file).Length, lines = tree.Source.LineCount,
				sha256 = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(file))).ToLowerInvariant(),
				rootSpan = new { tree.Root.Span.Start, tree.Root.Span.Length },
				tokenCount = tree.Tokens.Count, diagnosticCount = tree.Diagnostics.Count
			});
			try {
				Write(Path.Combine(folder, "ast", relativeKey + ".txt"), AstPrinter.Print(tree.Root));
			} catch (Exception ex) {
				Write(Path.Combine(folder, "ast", relativeKey + ".print-exception.txt"), ex.ToString());
				result.Failures.Add("AST text printer failed for " + relative);
			}
			WriteJson(Path.Combine(folder, "tokens", relativeKey + ".json"), tree.Tokens.Select(t => new {
				kind = t.Kind.ToString(), text = t.Text, value = t.Value?.ToString(),
				start = t.Span.Start, length = t.Span.Length, line = tree.Source.GetLineIndex(t.Span.Start) + 1,
				column = t.Span.Start - tree.Source.LineStarts[tree.Source.GetLineIndex(t.Span.Start)] + 1,
				t.IsMissing
			}).ToArray());
			WriteJson(Path.Combine(folder, "syntax", relativeKey + ".diagnostics.json"),
				tree.Diagnostics.Select(d => new {
					d.Message, d.Span.Start, d.Span.Length,
					line = tree.Source.GetLineIndex(d.Span.Start) + 1,
					column = d.Span.Start - tree.Source.LineStarts[tree.Source.GetLineIndex(d.Span.Start)] + 1,
					context = ContextFor(tree.Source, d.Span.Start)
				}).ToArray());
		}
		parseTimer.Stop();
		result.DurationsMs["parse"] = parseTimer.ElapsedMilliseconds;
		result.Counts["files"] = sources.Length;
		result.Counts["tokens"] = tokens;
		result.Counts["syntaxErrors"] = syntaxErrors;
		WriteJson(Path.Combine(folder, "token-kinds.json"), tokenCounts);
		WriteJson(Path.Combine(folder, "ast-kinds.json"), astCounts);
		result.Observations["syntax/errors"] = syntaxErrors.ToString(CultureInfo.InvariantCulture);

		if (test.Mode == "internal") {
			RunInternalIrVerifier(folder, result);
			return;
		}
		if (test.Mode == "parse") {
			if (test.Expected == "parse-reject" && syntaxErrors == 0)
				result.Failures.Add("Parser unexpectedly accepted a malformed source.");
			if (test.Expected == "pass" && syntaxErrors > 0)
				result.Failures.Add($"Parser reported {syntaxErrors} error(s) in valid source.");
			return;
		}
		if (syntaxErrors != 0 && test.Expected == "pass")
			result.Failures.Add($"Parser reported {syntaxErrors} error(s) before semantic analysis.");
		if (syntaxErrors != 0 && test.Expected == "observe")
			result.Notes.Add($"Observed {syntaxErrors} syntax errors; continuing best-effort semantic capture.");

		if (test.Mode is "both" or "lumine")
			CompileTarget("lumine", test, sourceDir, folder, result, clangAvailable);
		if (test.Mode is "both" or "native-library")
			CompileTarget("native", test, sourceDir, folder, result, clangAvailable);
	}

	private static void RunLexOnly(string[] sources, string sourceDir, string folder, Scenario test,
		ScenarioResult result) {
		var kinds = new SortedDictionary<string, int>(StringComparer.Ordinal);
		var allDiagnostics = new List<object>();
		var totalTokens = 0;
		foreach (var file in sources) {
			var relative = Path.GetRelativePath(sourceDir, file).Replace('\\', '/');
			var key = relative.Replace('/', '_');
			var source = new SourceText(File.ReadAllText(file));
			var lexer = new Lexer(source);
			var tokenList = lexer.Lex();
			totalTokens += tokenList.Count;
			foreach (var token in tokenList) {
				var name = token.Kind.ToString();
				kinds[name] = kinds.GetValueOrDefault(name) + 1;
			}
			WriteJson(Path.Combine(folder, "tokens", key + ".json"), tokenList.Select(t => new {
				kind = t.Kind.ToString(), text = t.Text, value = t.Value?.ToString(),
				start = t.Span.Start, length = t.Span.Length, t.IsMissing,
				line = source.GetLineIndex(t.Span.Start) + 1,
				column = t.Span.Start - source.LineStarts[source.GetLineIndex(t.Span.Start)] + 1
			}));
			WriteJson(Path.Combine(folder, "syntax", key + ".diagnostics.json"), lexer.Diagnostics.Select(d => new {
				d.Message, d.Span.Start, d.Span.Length,
				line = source.GetLineIndex(d.Span.Start) + 1,
				context = ContextFor(source, d.Span.Start)
			}));
			foreach (var d in lexer.Diagnostics) allDiagnostics.Add(new { relative, d.Message, start = d.Span.Start });
		}
		result.Counts["files"] = sources.Length;
		result.Counts["tokens"] = totalTokens;
		result.Counts["lexicalErrors"] = allDiagnostics.Count;
		WriteJson(Path.Combine(folder, "token-kinds.json"), kinds);
		WriteJson(Path.Combine(folder, "ast-kinds.json"), new Dictionary<string, int>());
		WriteJson(Path.Combine(folder, "lexer-diagnostics.json"), allDiagnostics);
		foreach (var required in test.RequiredTokenKinds)
			if (!kinds.ContainsKey(required))
				result.Failures.Add("Lexer did not produce required " + required);
		if (test.Expected == "pass" && allDiagnostics.Count > 0)
			result.Failures.Add("Unexpected lexer diagnostics: " + allDiagnostics.Count);
	}

	private static void RunInternalIrVerifier(string folder, ScenarioResult result) {
		var positive = new CyberLowFunction("identity", CyberLowType.I32,
			[CyberLowType.I32], [CyberLowType.I32], [CyberLowInstruction.Return(0)]);
		var valid = new CyberLowModule("valid", [], [], [], [positive], CyberLowModule.NoEntryPoint);
		CyberLowVerifier.Verify(valid);
		var invalid = new CyberLowFunction("uninitialized", CyberLowType.I32,
			[], [CyberLowType.I32, CyberLowType.I32],
			[CyberLowInstruction.Move(0, 1), CyberLowInstruction.Return(0)]);
		var invalidModule = new CyberLowModule("invalid", [], [], [], [invalid], CyberLowModule.NoEntryPoint);
		var rejected = false;
		try {
			CyberLowVerifier.Verify(invalidModule);
		} catch (InvalidOperationException ex) {
			rejected = true;
			Write(Path.Combine(folder, "invalid-low-ir-verifier.txt"), ex.ToString());
		}
		if (!rejected) result.Failures.Add("Low IR verifier accepted a use-before-definition instruction.");
		var casValid = CyberLowVerifier.IsValidCompareExchangeOrders(3, 1);
		var casInvalid = CyberLowVerifier.IsValidCompareExchangeOrders(1, 4);
		if (!casValid || casInvalid)
			result.Failures.Add("Low IR CAS memory-order validation violated expected ordering constraints.");
		Write(Path.Combine(folder, "low-ir-verifier.txt"),
			$"Valid parameter use accepted: true\nUse-before-definition rejected: {rejected}\n" +
			$"CAS(acq_rel,acquire) accepted: {casValid}\nCAS(acquire,seq_cst) accepted: {casInvalid}\n");
	}

	private static void CompileTarget(string target, Scenario test, string sourceDir, string folder,
		ScenarioResult result, bool clangAvailable) {
		var prefix = target + "/";
		var targetDir = Path.Combine(folder, target);
		Directory.CreateDirectory(targetDir);
		var root = Path.Combine(sourceDir,
			target == "native" ? "DiagnosticsNative.cyberproj" : "DiagnosticsLumine.cyberproj");
		object projectSettings = target == "native"
			? new {
				schemaVersion = 1, name = "DiagnosticsNative", root = "main.cyber",
					outputType = test.Mode == "native-library" ? "library" : "exe",
				language = "freestanding",
				target = new { runtime = "native", backend = "llvm", freestanding = true,
					triple = "x86_64-unknown-linux-gnu" }
			}
			: new {
				schemaVersion = 1, name = "DiagnosticsLumine", root = "main.cyber", outputType = "exe",
				language = "freestanding", target = "lumine"
			};
		WriteJson(root, projectSettings);
		CyberProject project;
		try {
			project = CyberProjectLoader.Load(root);
		} catch (Exception ex) {
			result.Failures.Add($"{prefix}Project load: {ex.Message}");
			Write(Path.Combine(targetDir, "project-exception.txt"), ex.ToString());
			return;
		}

		try {
			var watch = Stopwatch.StartNew();
			var layouts = CyberLowCompilation.AnalyzeTypeLayouts(project);
			watch.Stop();
			result.DurationsMs[prefix + "layout"] = watch.ElapsedMilliseconds;
			Write(Path.Combine(targetDir, "layouts.json"), CyberTypeLayoutFormatter.ToJson(layouts.Layouts));
			WriteJson(Path.Combine(targetDir, "layout-diagnostics.json"), DiagnosticModels(layouts.Diagnostics));
			result.Counts[prefix + "layouts"] = layouts.Layouts.Count;
			if (test.Expected == "pass") {
				var duplicates = layouts.Layouts.GroupBy(l => (l.Name, l.SourcePath, l.Kind))
					.Where(g => g.Count() > 1)
					.Select(g => g.Key.Name + " (" + g.Key.Kind + ")")
					.ToArray();
				if (duplicates.Length != 0)
					result.Failures.Add($"{prefix}Duplicate type layouts: {string.Join(", ", duplicates)}");
			}
			if (test.Id == "04_packed_layout" && layouts.Success) {
				var packet = layouts.Layouts.FirstOrDefault(l => l.Name == "Packet");
				if (packet is null || packet.Size != 5 || packet.Alignment != 1
					|| !packet.Fields.Any(f => f.Name == "count" && f.Offset == 1))
					result.Failures.Add($"{prefix}C ABI Packet must be size=5, align=1, count.offset=1.");
			}
			if (!layouts.Success && test.Expected == "pass")
				result.Failures.Add($"{prefix}Layout analysis failed: {string.Join("; ", layouts.Diagnostics.Select(d => d.Message))}");
		} catch (Exception ex) {
			Write(Path.Combine(targetDir, "layout-exception.txt"), ex.ToString());
			if (test.Expected == "pass") result.Failures.Add($"{prefix}Layout exception: {ex.Message}");
		}

		var lowWatch = Stopwatch.StartNew();
		var low = CyberLowCompilation.Build(project);
		lowWatch.Stop();
		result.DurationsMs[prefix + "lower"] = lowWatch.ElapsedMilliseconds;
		WriteJson(Path.Combine(targetDir, "compiler-diagnostics.json"), DiagnosticModels(low.Diagnostics));
		Write(Path.Combine(targetDir, "compiler-diagnostics.txt"),
			string.Join(Environment.NewLine, low.Diagnostics.Select(d => d.ToString())) + Environment.NewLine);
		result.Counts[prefix + "diagnostics"] = low.Diagnostics.Count;

		if (test.Expected == "reject") {
			if (low.Success) result.Failures.Add($"{prefix}Invalid program unexpectedly compiled.");
			if (!string.IsNullOrWhiteSpace(test.DiagnosticContains)
				&& !low.Diagnostics.Any(d => d.Message.Contains(test.DiagnosticContains, StringComparison.OrdinalIgnoreCase)))
				result.Failures.Add($"{prefix}Expected diagnostic missing: '{test.DiagnosticContains}'.");
			return;
		}

		result.Observations[prefix + "compileSuccess"] = low.Success.ToString();
		if (!low.Success || low.Module is null) {
			if (test.Expected == "observe")
				result.Notes.Add($"{prefix}Compilation rejected source (observation only).");
			else
				result.Failures.Add($"{prefix}Compilation failed: {string.Join("; ", low.Diagnostics.Select(d => d.Message))}");
			return;
		}
		var module = low.Module;
		result.Counts[prefix + "functions"] = module.Functions.Length;
		result.Counts[prefix + "globals"] = module.Globals.Length;
		result.Counts[prefix + "instructions"] = module.Functions.Sum(f => f.Code.Length);
		Write(Path.Combine(targetDir, "low-ir.txt"), DumpLowIr(module));
		for (var functionIndex = 0; functionIndex < module.Functions.Length; functionIndex++) {
			var function = module.Functions[functionIndex];
			try {
				Write(Path.Combine(targetDir, "cfg", functionIndex.ToString("D4",
					CultureInfo.InvariantCulture) + ".dot"),
					DumpCfgDot(function));
			} catch (Exception ex) {
				Write(Path.Combine(targetDir, "cfg", functionIndex.ToString("D4",
					CultureInfo.InvariantCulture) + ".error.txt"), ex.ToString());
			}
		}
		WriteJson(Path.Combine(targetDir, "low-ir-opcodes.json"),
			module.Functions.SelectMany(f => f.Code).GroupBy(op => op.Op.ToString())
				.OrderBy(g => g.Key, StringComparer.Ordinal)
				.ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal));
		WriteJson(Path.Combine(targetDir, "low-ir-summary.json"), new {
			module.Name, module.EntryFunction, constantCount = module.Constants.Length,
			stringCount = module.Strings.Length, hostImportCount = module.HostImports.Length,
			functions = module.Functions.Select(f => new {
				f.Name, returnType = f.ReturnType.ToString(), parameters = f.ParameterTypes.Select(t => t.ToString()).ToArray(),
				valueCount = f.ValueTypes.Length, instructionCount = f.Code.Length, f.IsExported,
				source = f.DebugInfo?.SourcePath
			}),
			globals = module.Globals.Select(g => new { g.Name, g.FilePath, g.Mutable, type = g.InitialValue.Type.ToString(), g.StorageBytes, g.StorageAlignment })
		});
		try {
			CyberLowVerifier.Verify(module);
		} catch (Exception ex) {
			Write(Path.Combine(targetDir, "low-ir-verifier-exception.txt"), ex.ToString());
			result.Failures.Add($"{prefix}Low IR verifier rejected generated module: {ex.Message}");
		}

		if (!string.IsNullOrWhiteSpace(test.WarningCode)
			&& !low.Diagnostics.Any(d => d.Code == test.WarningCode && d.Severity == CyberDiagnosticSeverity.Warning))
			result.Failures.Add($"{prefix}Missing required warning {test.WarningCode}.");
		if (!string.IsNullOrWhiteSpace(test.ForbidWarningCode)
			&& low.Diagnostics.Any(d => d.Code == test.ForbidWarningCode))
			result.Failures.Add($"{prefix}Unexpected warning {test.ForbidWarningCode}.");

		if (target == "native") EmitNative(project, module, test, targetDir, result, clangAvailable);
		else EmitLumine(project, test, targetDir, result);
	}

	private static void EmitNative(CyberProject project, CyberLowModule module, Scenario test,
		string dir, ScenarioResult result, bool clangAvailable) {
		var watch = Stopwatch.StartNew();
		try {
			var llvm = LlvmBackend.Emit(project, module);
			Write(Path.Combine(dir, "llvm", "module.ll"), llvm);
			foreach (var needle in test.RequiredIr)
				if (!llvm.Contains(needle, StringComparison.Ordinal))
					result.Failures.Add($"native/LLVM IR is missing '{needle}'.");

			var units = LlvmBackend.EmitUnits(project, module);
			result.Counts["native/llvmUnits"] = units.Count;
			WriteJson(Path.Combine(dir, "llvm", "units.json"), units.Select(u => new {
				u.Key, u.SourcePath, u.FunctionIndices, bytes = Encoding.UTF8.GetByteCount(u.LlvmIr)
			}));
			foreach (var unit in units)
				Write(Path.Combine(dir, "llvm", "units", unit.Key + ".ll"), unit.LlvmIr);

			var llvmFiles = units.Count == 0
				? new[] { Path.Combine(dir, "llvm", "module.ll") }
				: units.Select(u => Path.Combine(dir, "llvm", "units", u.Key + ".ll")).ToArray();
			if (!clangAvailable) {
				result.Notes.Add("native/Clang validation SKIPPED: clang not available (IR still captured).");
			} else {
				foreach (var path in llvmFiles) {
					if (TryRunProcess("llvm-as", [path, "-o", Path.ChangeExtension(path, ".bc")], 30000,
						out var assembled)) {
						Write(Path.ChangeExtension(path, ".llvm-as.txt"),
							"exit=" + assembled.ExitCode + "\n" + assembled.Stdout + "\n" + assembled.Stderr);
						if (assembled.ExitCode != 0) result.Notes.Add("llvm-as verification failed; check version compatibility.");
					}
					var objPath = Path.ChangeExtension(path, ".o");
					var command = new[] { "-Wno-override-module", "-x", "ir", "-c", path, "-o", objPath };
					if (!TryRunProcess("clang", command, 60000, out var check)) {
						result.Failures.Add($"native/Clang could not start for {Path.GetFileName(path)}.");
						continue;
					}
					Write(Path.ChangeExtension(path, ".clang.txt"),
						"clang " + string.Join(" ", command) + "\nexit=" + check.ExitCode + "\n" + check.Stdout + "\n" + check.Stderr);
					if (check.ExitCode != 0)
						result.Failures.Add($"native/Clang rejected {Path.GetFileName(path)} (exit {check.ExitCode}).");
					else {
						var objectFile = Path.ChangeExtension(path, ".o");
						if (TryRunProcess("llvm-objdump", ["--section-headers", "--syms", objectFile], 30000,
							out var dump))
							Write(Path.ChangeExtension(path, ".object-inspect.txt"),
								"exit=" + dump.ExitCode + "\n" + dump.Stdout + "\n" + dump.Stderr);
					}
				}
			}
		} catch (Exception ex) {
			Write(Path.Combine(dir, "llvm", "exception.txt"), ex.ToString());
			result.Failures.Add("native/LLVM emission: " + ex.Message);
		} finally { watch.Stop();
		result.DurationsMs["native/llvm"] = watch.ElapsedMilliseconds; }
	}

	private static void EmitLumine(CyberProject project, Scenario test, string dir, ScenarioResult result) {
		var watch = Stopwatch.StartNew();
		try {
			var compiled = CyberCompilation.Build(project);
			WriteJson(Path.Combine(dir, "lumine", "backend-diagnostics.json"), DiagnosticModels(compiled.Diagnostics));
			if (!compiled.Success || compiled.Assembly is null) {
				if (test.Expected == "observe") result.Notes.Add("lumine/Backend declined source (observation only).");
				else result.Failures.Add("lumine/Backend failed: " + string.Join("; ",
					compiled.Diagnostics.Select(d => d.Message)));
				return;
			}
			var asm = compiled.Assembly;
			asm.Save(Path.Combine(dir, "lumine", "module.lumexe"));
			Write(Path.Combine(dir, "lumine", "bytecode.txt"), DumpBytecode(asm));
			result.Counts["lumine/functions"] = asm.Functions.Length;
			try {
				using var vm = new LumineVm(asm);
				var actual = vm.Run();
				Write(Path.Combine(dir, "lumine", "run.txt"), "RETURN " + actual + " (" + actual.Type + ")\n");
				result.Observations["lumine/return"] = actual.ToString();
				if (test.Expected == "trap")
					result.Failures.Add("lumine/Expected a checked-overflow trap; execution completed normally.");
				else if (test.ExpectedValue is long expected && actual.AsI64() != expected)
					result.Failures.Add($"lumine/Expected {expected}, got {actual.AsI64()}.");
			} catch (LumineTrap ex) {
				Write(Path.Combine(dir, "lumine", "run.txt"), "TRAP " + ex + "\n");
				result.Observations["lumine/trap"] = ex.Message;
				if (test.Expected != "trap" && test.Expected != "observe")
					result.Failures.Add("lumine/Unexpected VM trap: " + ex.Message);
			}
		} catch (Exception ex) {
			Write(Path.Combine(dir, "lumine", "exception.txt"), ex.ToString());
			result.Failures.Add("lumine/Compilation/execution: " + ex.Message);
		} finally { watch.Stop();
		result.DurationsMs["lumine/backend+run"] = watch.ElapsedMilliseconds; }
	}

	private static string DumpLowIr(CyberLowModule module) {
		var sb = new StringBuilder();
		sb.AppendLine($"LOW IR module {module.Name} entry={module.EntryFunction}");
		sb.AppendLine("CONSTANTS");
		for (var i = 0; i < module.Constants.Length; i++)
			sb.AppendLine($"  c{i}: {module.Constants[i].Type} 0x{module.Constants[i].Bits:x16}");
		sb.AppendLine("GLOBALS");
		for (var i = 0; i < module.Globals.Length; i++) {
			var g = module.Globals[i];
			sb.AppendLine($"  g{i}: {g.Name} ({g.FilePath}) type={g.InitialValue.Type} bits=0x{g.InitialValue.Bits:x16} mutable={g.Mutable} bytes={g.StorageBytes} align={g.StorageAlignment} init={Convert.ToHexString(g.InitialBytes ?? [])}");
		}
		for (var i = 0; i < module.Functions.Length; i++) {
			var f = module.Functions[i];
			sb.AppendLine($"\nFUNCTION {i} {f.Name} ({string.Join(", ", f.ParameterTypes)}) -> {f.ReturnType}");
			sb.AppendLine("  value types: " + string.Join(", ", f.ValueTypes.Select((t, index) => $"%{index}:{t}")));
			for (var pc = 0; pc < f.Code.Length; pc++) {
				var ins = f.Code[pc];
				sb.AppendLine($"  {pc,5}: {ins.Op,-23} A={ins.A} B={ins.B} C={ins.C} D={ins.D} E={ins.E} F={ins.F}");
			}
			try {
				var cfg = CyberLowControlFlowGraph.Build(f);
				sb.AppendLine("  CFG blocks: " + cfg.Blocks.Length);
				foreach (var block in cfg.Blocks)
					sb.AppendLine($"    block {block.Id}: [{block.Start},{block.EndExclusive})");
			} catch (Exception ex) {
				sb.AppendLine("  CFG FAILED: " + ex.Message);
			}
		}
		return sb.ToString();
	}

	private static string DumpCfgDot(CyberLowFunction function) {
		var graph = CyberLowControlFlowGraph.Build(function);
		var sb = new StringBuilder();
		sb.AppendLine("digraph cyber_cfg {");
		sb.AppendLine("  rankdir=TB;");
		sb.AppendLine("  node [shape=box,fontname=Consolas];");
		sb.AppendLine("  label=\"" + function.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\";");
		foreach (var block in graph.Blocks) {
			sb.AppendLine($"  B{block.Id} [label=\"B{block.Id} [{block.Start},{block.EndExclusive})\"];");
			foreach (var successor in block.Successors)
				sb.AppendLine($"  B{block.Id} -> B{successor};");
		}
		sb.AppendLine("}");
		return sb.ToString();
	}

	private static string DumpBytecode(LumineAssembly asm) {
		var sb = new StringBuilder();
		sb.AppendLine($"Lumine assembly {asm.Name}, version={asm.Version}, kind={asm.Kind}, ABI={asm.Abi}, entry={asm.EntryFunction}");
		for (var i = 0; i < asm.Functions.Length; i++) {
			var f = asm.Functions[i];
			sb.AppendLine($"FUNCTION {i} {f.Name} ({string.Join(", ", f.ParameterTypes)}) -> {f.ReturnType}");
			sb.AppendLine("  registers: " + string.Join(", ", f.RegisterTypes.Select((t, index) => $"%{index}:{t}")));
			for (var pc = 0; pc < f.Code.Length; pc++) {
				var ins = f.Code[pc];
				sb.AppendLine($"  {pc,5}: {ins.Op,-20} A={ins.A} B={ins.B} C={ins.C} D={ins.D}");
			}
		}
		return sb.ToString();
	}

	private static object[] DiagnosticModels(IReadOnlyList<CyberCompilationDiagnostic> diagnostics) =>
		diagnostics.Select(d => (object)new {
			d.Code, severity = d.Severity.ToString(), d.Message,
			d.FilePath, spanStart = d.Span.Start, spanLength = d.Span.Length
		}).ToArray();

	private static string BuildReport(List<ScenarioResult> results, DateTimeOffset start, DateTimeOffset finish) {
		var sb = new StringBuilder();
		var passed = results.Count(r => r.Outcome == "PASS");
		var observed = results.Count(r => r.Outcome == "OBSERVE");
		sb.AppendLine("# Cyber Deep Diagnostics — отчёт").AppendLine();
		sb.AppendLine($"- Начало (UTC): {start:O}");
		sb.AppendLine($"- Конец (UTC): {finish:O}");
		sb.AppendLine($"- Сценарии: **{results.Count}**, PASS: **{passed}**, OBSERVE: **{observed}**, FAIL: **{results.Count-passed-observed}**");
		sb.AppendLine("- Содержимое: исходники, AST, токены, layout, Low IR, LLVM IR, байткод Lumine, диагностические сообщения, журналы Clang и контрольные суммы.").AppendLine();
		sb.AppendLine("| Сценарий | Подсистема | Цель | Статус | Время, мс |");
		sb.AppendLine("|---|---|---|---|---:|");
		foreach (var r in results)
			sb.AppendLine($"| {r.Id} | {r.Category} | {r.Expected} | {r.Outcome} | {r.DurationsMs.GetValueOrDefault("total")} |");
		sb.AppendLine().AppendLine("## Неуспешные проверки").AppendLine();
		foreach (var r in results.Where(r => !r.Passed)) {
			sb.AppendLine("### " + r.Id);
			foreach (var failure in r.Failures) sb.AppendLine("- " + failure.Replace("\n", " "));
			sb.AppendLine();
		}
		if (results.All(r => r.Passed)) sb.AppendLine("Ни один сценарий не завершился ошибкой.");
		sb.AppendLine().AppendLine("## Интерпретация").AppendLine();
		sb.AppendLine("PASS означает совпадение с ожиданиями набора. OBSERVE означает сохранение артефактов без независимого эталона; это не успех семантики.");
		sb.AppendLine("Сводка покрытия находится в syntax-coverage.json / syntax-coverage.md. Не встреченные виды AST и токенов перечислены отдельно.");
		sb.AppendLine("PASS не является доказательством отсутствия всех ошибок компилятора.");
		sb.AppendLine("SKIPPED в журнале Clang означает, что синтаксис LLVM IR не был проверен внешней утилитой.");
		sb.AppendLine("Ожидаемые отклонения семантики (`reject`) считаются успешными только при реальном отказе компилятора.");
		return sb.ToString();
	}

	private static string BuildCsv(List<ScenarioResult> results) {
		var sb = new StringBuilder("id,category,mode,expected,status,duration_ms,errors\n");
		foreach (var r in results) {
			static string Esc(string text) => "\"" + text.Replace("\"", "\"\"").Replace('\n', ' ') + "\"";
			sb.AppendLine($"{Esc(r.Id)},{Esc(r.Category)},{Esc(r.Mode)},{Esc(r.Expected)},{r.Outcome},{r.DurationsMs.GetValueOrDefault("total")},{Esc(string.Join("; ", r.Failures))}");
		}
		return sb.ToString();
	}

	private static void SaveHashes(string directory) {
		// The PowerShell wrapper owns build-logs/ and phase-trace.jsonl during
		// this process. In particular, Tee-Object holds deep-suite.log open on
		// Windows; hashing it here crashes the runner after all scenarios.
		// The wrapper creates the final complete SHA256 manifest after exit.
		var entries = Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
			.Select(path => (Path: path, Relative: Path.GetRelativePath(directory, path).Replace('\\', '/')))
			.Where(item => item.Relative != "SHA256SUMS.txt"
				&& item.Relative != "phase-trace.jsonl"
				&& !item.Relative.StartsWith("build-logs/", StringComparison.OrdinalIgnoreCase))
			.OrderBy(item => item.Relative, StringComparer.Ordinal)
			.Select(item => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(item.Path))).ToLowerInvariant()
				+ "  " + item.Relative);
		Write(Path.Combine(directory, "SHA256SUMS.txt"), string.Join("\n", entries) + "\n");
	}

	private static bool TryRunProcess(string file, IReadOnlyList<string> arguments, int timeoutMs,
		out ProcessResult result) {
		result = new ProcessResult(-1, "", "");
		try {
			var start = new ProcessStartInfo(file) {
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};
			foreach (var arg in arguments) start.ArgumentList.Add(arg);
			using var process = Process.Start(start);
			if (process is null) return false;
			var stdout = process.StandardOutput.ReadToEndAsync();
			var stderr = process.StandardError.ReadToEndAsync();
			if (!process.WaitForExit(timeoutMs)) {
				process.Kill(entireProcessTree: true);
				result = new ProcessResult(124, stdout.GetAwaiter().GetResult(),
					"Timed out after " + timeoutMs + " ms\n" + stderr.GetAwaiter().GetResult());
				return true;
			}
			Task.WaitAll(stdout, stderr);
			result = new ProcessResult(process.ExitCode, stdout.Result, stderr.Result);
			return true;
		} catch (System.ComponentModel.Win32Exception) {
			return false;
		} catch (FileNotFoundException) {
			return false;
		}
	}

	private readonly record struct ProcessResult(int ExitCode, string Stdout, string Stderr);

	private static string? Option(string[] args, string key) {
		for (var i = 0; i + 1 < args.Length; i++)
			if (string.Equals(args[i], key, StringComparison.Ordinal)) return args[i + 1];
		return null;
	}
	private static void WriteJson(string path, object? value) => Write(path, JsonSerializer.Serialize(value,
		JsonOptions) + "\n");
	private static void Write(string path, string value) {
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, value, new UTF8Encoding(false));
	}
}
