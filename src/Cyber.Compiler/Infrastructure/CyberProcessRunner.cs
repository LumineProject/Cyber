using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;

namespace Cyber.Compiler.Infrastructure;

public sealed record CyberProcessResult(int ExitCode, string StandardOutput, string StandardError,
	bool TimedOut = false);

/// <summary>Safe synchronous external-process runner used by compiler toolchain integrations.</summary>
public static class CyberProcessRunner {
	private const int DefaultCaptureCharacters = 1024 * 1024;

	public static CyberProcessResult Run(
		string tool,
		IEnumerable<string> arguments,
		string? workingDirectory,
		TimeSpan timeout,
		int captureCharacters = DefaultCaptureCharacters,
		CancellationToken cancellationToken = default) {
		var start = new ProcessStartInfo {
			FileName = tool,
			WorkingDirectory = string.IsNullOrWhiteSpace(workingDirectory) ? Environment.CurrentDirectory : workingDirectory,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			CreateNoWindow = true
		};
		foreach (var argument in arguments) start.ArgumentList.Add(argument);

		using var process = Process.Start(start) ?? throw new InvalidOperationException($"Could not start '{tool}'.");
		var stdout = new BoundedTextCapture(captureCharacters);
		var stderr = new BoundedTextCapture(captureCharacters);
		var stdoutTask = PumpAsync(process.StandardOutput, stdout);
		var stderrTask = PumpAsync(process.StandardError, stderr);
		var stopwatch = Stopwatch.StartNew();
		while (!process.WaitForExit(100)) {
			if (cancellationToken.IsCancellationRequested) {
				Terminate(process);
				Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
				cancellationToken.ThrowIfCancellationRequested();
			}
			if (timeout > TimeSpan.Zero && stopwatch.Elapsed >= timeout) {
				Terminate(process);
				Task.WaitAll([stdoutTask, stderrTask], TimeSpan.FromSeconds(5));
				return new CyberProcessResult(-1, stdout.ToString(), stderr.ToString(), TimedOut: true);
			}
		}
		Task.WaitAll(stdoutTask, stderrTask);
		return new CyberProcessResult(process.ExitCode, stdout.ToString(), stderr.ToString());
	}


	private static void Terminate(Process process) {
		try {
			process.Kill(entireProcessTree: true); } catch (InvalidOperationException) {
		}
		try {
			process.WaitForExit(); } catch (InvalidOperationException) {
		}
	}

	private static async Task PumpAsync(StreamReader reader, BoundedTextCapture capture) {
		var buffer = new char[4096];
		while (true) {
			var read = await reader.ReadAsync(buffer).ConfigureAwait(false);
			if (read == 0) return;
			capture.Append(buffer.AsSpan(0, read));
		}
	}

	private sealed class BoundedTextCapture(int limit) {
		private readonly int _limit = Math.Max(4096, limit);
		private readonly StringBuilder _head = new();
		private readonly StringBuilder _tail = new();
		private bool _truncated;
		private readonly object _gate = new();

		public void Append(ReadOnlySpan<char> value) {
			lock (_gate) {
				var headLimit = _limit / 2;
				if (_head.Length < headLimit) {
					var take = Math.Min(headLimit - _head.Length, value.Length);
					_head.Append(value[..take]);
					value = value[take..];
				}
				if (value.IsEmpty) return;
				_truncated = true;
				_tail.Append(value);
				var tailLimit = _limit - headLimit;
				if (_tail.Length > tailLimit)
					_tail.Remove(0, _tail.Length - tailLimit);
			}
		}

		public override string ToString() {
			lock (_gate)
				return _truncated ? _head.ToString() + Environment.NewLine + "... output truncated ..." + Environment.NewLine + _tail.ToString() : _head.ToString();
		}
	}
}

public static class CyberToolIdentity {
	private static readonly ConcurrentDictionary<string, string> Cache = new(StringComparer.Ordinal);

	public static string Get(string tool) => Cache.GetOrAdd(tool, static name => {
		try {
			var result = CyberProcessRunner.Run(name, ["--version"], Environment.CurrentDirectory, TimeSpan.FromSeconds(10), 64 * 1024);
			var firstLine = result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
				?? result.StandardError.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()
				?? "unknown-version";
			return name + "|" + firstLine.Trim();
		}
		catch {
			return name + "|unavailable";
		}
	});
}
