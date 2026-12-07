namespace Lumine;

public delegate LValue LumineHostFunction(ReadOnlySpan<LValue> args);
public delegate LValue LumineContextHostFunction(LumineVm vm, LumineAssembly module, ReadOnlySpan<LValue> args);

public sealed class LumineHost {
	private readonly Dictionary<string, LumineHostFunction> _functions = new(StringComparer.Ordinal);
	private readonly Dictionary<string, LumineContextHostFunction> _contextFunctions = new(StringComparer.Ordinal);

	public void Register(string name, LumineHostFunction function) => _functions[name] = function;
	public void RegisterContextual(string name,
		LumineContextHostFunction function) => _contextFunctions[name] = function;

	public bool Unregister(string name) => _functions.Remove(name) | _contextFunctions.Remove(name);
	public bool Contains(string name) => _functions.ContainsKey(name) || _contextFunctions.ContainsKey(name);

	internal bool TryResolveContextual(string name, out LumineContextHostFunction function) =>
		_contextFunctions.TryGetValue(name, out function!);

	public LumineHostFunction Resolve(string name) =>
		_functions.TryGetValue(name, out var function)
			? function
			: throw new LumineTrap($"Host import '{name}' is not bound.");

	public static LumineHost CreateDefault() {
		var host = new LumineHost();

		// Raw standard-output syscall used by std/console.cyber. Formatting, Unicode
		// transcoding and Write/WriteLine semantics live entirely in the Cyber stdlib.
		host.RegisterContextual("cyber.sys.console.write_bytes", (vm, _, args) => {
			RequireArgs(args, 2);
			var pointer = args[0].AsU64();
			var length64 = args[1].AsU64();
			if (length64 > int.MaxValue) throw new LumineTrap("Console byte write exceeds the host buffer limit.");
			var bytes = vm.Memory.ReadBytes(pointer, checked((int)length64));
			var output = Console.OpenStandardOutput();
			output.Write(bytes, 0, bytes.Length);
			output.Flush();
			return LValue.Void;
		});

		// OS entropy and clocks are explicit capability-gated syscalls. Algorithms and
		// time arithmetic remain source-owned in std/random, std/crypto and std/time.
		host.RegisterContextual("cyber.random.secure.fill", (vm, _, args) => {
			RequireArgs(args, 2);
			var pointer = args[0].AsU64();
			var length64 = args[1].AsU64();
			if (length64 > int.MaxValue) throw new LumineTrap("Secure random request exceeds the host buffer limit.");
			var bytes = new byte[checked((int)length64)];
			try {
				System.Security.Cryptography.RandomNumberGenerator.Fill(bytes);
				vm.Memory.Write(pointer, bytes);
				return LValue.Void;
			}
			finally {
				System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes);
			}
		});
		host.Register("cyber.time.wall.unix_ms", args => {
			RequireArgs(args, 0);
			return LValue.I64(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
		});
		host.Register("cyber.time.monotonic.ns", args => {
			RequireArgs(args, 0);
			var timestamp = System.Diagnostics.Stopwatch.GetTimestamp();
			var frequency = System.Diagnostics.Stopwatch.Frequency;
			if (timestamp < 0 || frequency <= 0) throw new LumineTrap("Monotonic clock is unavailable.");
			var seconds = timestamp / frequency;
			var remainder = timestamp % frequency;
			var nanoseconds = checked((ulong)seconds * 1_000_000_000UL + ((ulong)remainder * 1_000_000_000UL) / (ulong)frequency);
			return LValue.U64(nanoseconds);
		});

		// Process environment services use UTF-8 pointer/length pairs just like the file-system API.
		// They are isolated behind LumineCapability.Environment by LumineSecurityPolicy.
		host.RegisterContextual("cyber.env.variable.length", (vm, _, args) => {
			RequireArgs(args, 2);
			var name = DecodeUtf8Text(vm.Memory, args[0].AsU64(), args[1].AsU64(), "environment variable name", 64 * 1024, allowEmpty: false);
			try {
				var value = Environment.GetEnvironmentVariable(name);
				if (value is null) return LValue.Isize(-1);
				return LValue.Isize(System.Text.Encoding.UTF8.GetByteCount(value));
			}
			catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException) {
				throw new LumineTrap($"Unable to read environment variable '{name}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.env.variable.read", (vm, _, args) => {
			RequireArgs(args, 4);
			var name = DecodeUtf8Text(vm.Memory, args[0].AsU64(), args[1].AsU64(), "environment variable name", 64 * 1024, allowEmpty: false);
			string value;
			try { value = Environment.GetEnvironmentVariable(name) ?? throw new LumineTrap($"Environment variable '{name}' no longer exists."); }
			catch (LumineTrap) { throw; }
			catch (Exception ex) when (ex is ArgumentException or System.Security.SecurityException) {
				throw new LumineTrap($"Unable to read environment variable '{name}': {ex.Message}");
			}
			var bytes = System.Text.Encoding.UTF8.GetBytes(value);
			var capacity = args[3].AsU64();
			if ((ulong)bytes.Length > capacity) throw new LumineTrap("Environment destination buffer is too small.");
			if (bytes.Length != 0) vm.Memory.Write(args[2].AsU64(), bytes);
			return LValue.Usize((ulong)bytes.Length);
		});
		host.RegisterContextual("cyber.env.variable.set", (vm, _, args) => {
			RequireArgs(args, 4);
			var name = DecodeUtf8Text(vm.Memory, args[0].AsU64(), args[1].AsU64(), "environment variable name", 64 * 1024, allowEmpty: false);
			var value = DecodeUtf8Text(vm.Memory, args[2].AsU64(), args[3].AsU64(), "environment variable value", 16 * 1024 * 1024, allowEmpty: true);
			try { Environment.SetEnvironmentVariable(name, value); return LValue.Void; }
			catch (Exception ex) when (ex is ArgumentException or PlatformNotSupportedException or System.Security.SecurityException) {
				throw new LumineTrap($"Unable to set environment variable '{name}': {ex.Message}");
			}
		});
		host.Register("cyber.env.current_directory.length", args => {
			RequireArgs(args, 0);
			return LValue.Usize((ulong)System.Text.Encoding.UTF8.GetByteCount(Environment.CurrentDirectory));
		});
		host.RegisterContextual("cyber.env.current_directory.read", (vm, _, args) => {
			RequireArgs(args, 2);
			var bytes = System.Text.Encoding.UTF8.GetBytes(Environment.CurrentDirectory);
			var capacity = args[1].AsU64();
			if ((ulong)bytes.Length > capacity) throw new LumineTrap("Current-directory destination buffer is too small.");
			if (bytes.Length != 0) vm.Memory.Write(args[0].AsU64(), bytes);
			return LValue.Usize((ulong)bytes.Length);
		});
		host.RegisterContextual("cyber.env.current_directory.set", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Text(vm.Memory, args[0].AsU64(), args[1].AsU64(), "current directory", 1024 * 1024, allowEmpty: false);
			try { Environment.CurrentDirectory = path; return LValue.Void; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to set current directory to '{path}': {ex.Message}");
			}
		});
		host.Register("cyber.env.processor_count", args => {
			RequireArgs(args, 0);
			return LValue.I32(Environment.ProcessorCount);
		});

		// UTF-8 file-system syscalls used by std/filesystem. Paths are explicit pointer/length
		// pairs so the API is independent from the project's configurable `string` ABI.
		host.RegisterContextual("cyber.fs.file.exists", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			return LValue.Bool(File.Exists(path));
		});
		host.RegisterContextual("cyber.fs.file.length", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			try { return LValue.I64(new FileInfo(path).Length); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to read file length for '{path}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.file.read_all", (vm, _, args) => {
			RequireArgs(args, 4);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			var capacity64 = args[3].AsU64();
			if (capacity64 > int.MaxValue) throw new LumineTrap("File read exceeds the host buffer limit.");
			try {
				var bytes = File.ReadAllBytes(path);
				if ((ulong)bytes.Length > capacity64) throw new LumineTrap("File grew while it was being read.");
				vm.Memory.Write(args[2].AsU64(), bytes);
				return LValue.Usize((ulong)bytes.Length);
			}
			catch (LumineTrap) { throw; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to read file '{path}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.file.write_all", (vm, _, args) => {
			RequireArgs(args, 5);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			var length64 = args[3].AsU64();
			if (length64 > int.MaxValue) throw new LumineTrap("File write exceeds the host buffer limit.");
			var bytes = vm.Memory.ReadBytes(args[2].AsU64(), checked((int)length64));
			try {
				if (args[4].AsBool()) {
					using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
					stream.Write(bytes);
				}
				else File.WriteAllBytes(path, bytes);
				return LValue.Void;
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to write file '{path}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.file.delete", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			if (!File.Exists(path)) return LValue.Bool(false);
			try { File.Delete(path); return LValue.Bool(true); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to delete file '{path}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.file.copy", (vm, _, args) => {
			RequireArgs(args, 5);
			var source = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			var destination = DecodeUtf8Path(vm.Memory, args[2].AsU64(), args[3].AsU64());
			try { File.Copy(source, destination, args[4].AsBool()); return LValue.Void; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to copy '{source}' to '{destination}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.file.move", (vm, _, args) => {
			RequireArgs(args, 5);
			var source = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			var destination = DecodeUtf8Path(vm.Memory, args[2].AsU64(), args[3].AsU64());
			try { File.Move(source, destination, args[4].AsBool()); return LValue.Void; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to move '{source}' to '{destination}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.directory.exists", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			return LValue.Bool(Directory.Exists(path));
		});
		host.RegisterContextual("cyber.fs.directory.create", (vm, _, args) => {
			RequireArgs(args, 2);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			try { Directory.CreateDirectory(path); return LValue.Void; }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to create directory '{path}': {ex.Message}");
			}
		});
		host.RegisterContextual("cyber.fs.directory.delete", (vm, _, args) => {
			RequireArgs(args, 3);
			var path = DecodeUtf8Path(vm.Memory, args[0].AsU64(), args[1].AsU64());
			if (!Directory.Exists(path)) return LValue.Bool(false);
			try { Directory.Delete(path, args[2].AsBool()); return LValue.Bool(true); }
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) {
				throw new LumineTrap($"Unable to delete directory '{path}': {ex.Message}");
			}
		});

		RegisterIntegerParsing(host, "i8", LType.I8);
		RegisterIntegerParsing(host, "i16", LType.I16);
		RegisterIntegerParsing(host, "i32", LType.I32);
		RegisterIntegerParsing(host, "i64", LType.I64);
		RegisterIntegerParsing(host, "u8", LType.U8);
		RegisterIntegerParsing(host, "u16", LType.U16);
		RegisterIntegerParsing(host, "u32", LType.U32);
		RegisterIntegerParsing(host, "u64", LType.U64);
		RegisterIntegerParsing(host, "isize", LType.Isize);
		RegisterIntegerParsing(host, "usize", LType.Usize);

		RegisterScalarValueMembers(host, "bool", LType.Bool);
		RegisterScalarValueMembers(host, "i8", LType.I8);
		RegisterScalarValueMembers(host, "i16", LType.I16);
		RegisterScalarValueMembers(host, "i32", LType.I32);
		RegisterScalarValueMembers(host, "i64", LType.I64);
		RegisterScalarValueMembers(host, "u8", LType.U8);
		RegisterScalarValueMembers(host, "u16", LType.U16);
		RegisterScalarValueMembers(host, "u32", LType.U32);
		RegisterScalarValueMembers(host, "u64", LType.U64);
		RegisterScalarValueMembers(host, "isize", LType.Isize);
		RegisterScalarValueMembers(host, "usize", LType.Usize);
		RegisterScalarValueMembers(host, "f32", LType.F32);
		RegisterScalarValueMembers(host, "f64", LType.F64);

		// Cyber runtime services. These are contextual imports because handles are scoped
		// to the current VM rather than process-global state.
		host.RegisterContextual("cyber.task.delay", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.Tasks.Delay(checked((int)args[0].AsI64())));
		});
		host.RegisterContextual("cyber.task.spawn0", (vm, _, args) => {
			RequireArgs(args, 1);
			var functionIndex = checked((int)args[0].AsI64());
			return LValue.U64(vm.Services.Tasks.Run(_ => {
				using var child = vm.ForkForConcurrentExecution();
				return child.Invoke(functionIndex, Array.Empty<LValue>());
			}));
		});
		host.RegisterContextual("cyber.task.completed_void", (vm, _, args) => {
			RequireArgs(args, 0);
			return LValue.U64(vm.Services.Tasks.Completed(LValue.Void));
		});
		RegisterTaskCompleted(host, "cyber.task.completed_bool", LType.Bool);
		RegisterTaskCompleted(host, "cyber.task.completed_i8", LType.I8);
		RegisterTaskCompleted(host, "cyber.task.completed_i16", LType.I16);
		RegisterTaskCompleted(host, "cyber.task.completed_i32", LType.I32);
		RegisterTaskCompleted(host, "cyber.task.completed_i64", LType.I64);
		RegisterTaskCompleted(host, "cyber.task.completed_u8", LType.U8);
		RegisterTaskCompleted(host, "cyber.task.completed_u16", LType.U16);
		RegisterTaskCompleted(host, "cyber.task.completed_u32", LType.U32);
		RegisterTaskCompleted(host, "cyber.task.completed_u64", LType.U64);
		RegisterTaskCompleted(host, "cyber.task.completed_isize", LType.Isize);
		RegisterTaskCompleted(host, "cyber.task.completed_usize", LType.Usize);
		RegisterTaskCompleted(host, "cyber.task.completed_f32", LType.F32);
		RegisterTaskCompleted(host, "cyber.task.completed_f64", LType.F64);
		RegisterTaskCompleted(host, "cyber.task.completed_ptr", LType.Ptr);
		host.RegisterContextual("cyber.task.await_void", (vm, _, args) => {
			RequireArgs(args, 1);
			var value = vm.Services.Tasks.Await(args[0].AsU64());
			if (value.Type != LType.Void) throw new LumineTrap($"Task result is {value.Type}, expected void.");
			return LValue.Void;
		});
		RegisterTaskAwait(host, "cyber.task.await_bool", LType.Bool);
		RegisterTaskAwait(host, "cyber.task.await_i8", LType.I8);
		RegisterTaskAwait(host, "cyber.task.await_i16", LType.I16);
		RegisterTaskAwait(host, "cyber.task.await_i32", LType.I32);
		RegisterTaskAwait(host, "cyber.task.await_i64", LType.I64);
		RegisterTaskAwait(host, "cyber.task.await_u8", LType.U8);
		RegisterTaskAwait(host, "cyber.task.await_u16", LType.U16);
		RegisterTaskAwait(host, "cyber.task.await_u32", LType.U32);
		RegisterTaskAwait(host, "cyber.task.await_u64", LType.U64);
		RegisterTaskAwait(host, "cyber.task.await_isize", LType.Isize);
		RegisterTaskAwait(host, "cyber.task.await_usize", LType.Usize);
		RegisterTaskAwait(host, "cyber.task.await_f32", LType.F32);
		RegisterTaskAwait(host, "cyber.task.await_f64", LType.F64);
		RegisterTaskAwait(host, "cyber.task.await_ptr", LType.Ptr);
		host.RegisterContextual("cyber.task.status", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32((int)vm.Services.Tasks.GetState(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.task.cancel", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Tasks.Cancel(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.task.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Tasks.Release(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.task.when_all2", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.U64(vm.Services.Tasks.WhenAll(args[0].AsU64(), args[1].AsU64()));
		});
		host.RegisterContextual("cyber.task.when_any2", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.U64(vm.Services.Tasks.WhenAny(args[0].AsU64(), args[1].AsU64()));
		});

		host.RegisterContextual("cyber.thread.spawn0", (vm, _, args) => {
			RequireArgs(args, 1);
			var functionIndex = checked((int)args[0].AsI64());
			return LValue.U64(vm.Services.Threads.Start(() => {
				using var child = vm.ForkForConcurrentExecution();
				child.Invoke(functionIndex, Array.Empty<LValue>());
			}));
		});
		host.RegisterContextual("cyber.thread.join", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Threads.Join(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.thread.is_alive", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Threads.IsAlive(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.thread.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Threads.Release(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.thread.current_id", (_, _, args) => {
			RequireArgs(args, 0);
			return LValue.I32(LumineThreadService.CurrentManagedThreadId);
		});
		host.RegisterContextual("cyber.thread.sleep", (_, _, args) => {
			RequireArgs(args, 1);
			LumineThreadService.Sleep(checked((int)args[0].AsI64()));
			return LValue.Void;
		});
		host.RegisterContextual("cyber.thread.yield", (_, _, args) => {
			RequireArgs(args, 0);
			LumineThreadService.Yield();
			return LValue.Void;
		});

		host.RegisterContextual("cyber.channel.create", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.Channels.Create(checked((int)args[0].AsI64())));
		});
		RegisterChannelTyped(host, "bool", LType.Bool);
		RegisterChannelTyped(host, "i8", LType.I8);
		RegisterChannelTyped(host, "i16", LType.I16);
		RegisterChannelTyped(host, "i32", LType.I32);
		RegisterChannelTyped(host, "i64", LType.I64);
		RegisterChannelTyped(host, "u8", LType.U8);
		RegisterChannelTyped(host, "u16", LType.U16);
		RegisterChannelTyped(host, "u32", LType.U32);
		RegisterChannelTyped(host, "u64", LType.U64);
		RegisterChannelTyped(host, "isize", LType.Isize);
		RegisterChannelTyped(host, "usize", LType.Usize);
		RegisterChannelTyped(host, "f32", LType.F32);
		RegisterChannelTyped(host, "f64", LType.F64);
		RegisterChannelTyped(host, "ptr", LType.Ptr);
		host.RegisterContextual("cyber.channel.close", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Channels.Close(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.channel.count", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Channels.Count(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.channel.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Channels.Release(args[0].AsU64()));
		});

		host.RegisterContextual("cyber.actor.create_mailbox", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.Actors.CreateMailboxActor(checked((int)args[0].AsI64())));
		});
		RegisterActorTyped(host, "bool", LType.Bool);
		RegisterActorTyped(host, "i8", LType.I8);
		RegisterActorTyped(host, "i16", LType.I16);
		RegisterActorTyped(host, "i32", LType.I32);
		RegisterActorTyped(host, "i64", LType.I64);
		RegisterActorTyped(host, "u8", LType.U8);
		RegisterActorTyped(host, "u16", LType.U16);
		RegisterActorTyped(host, "u32", LType.U32);
		RegisterActorTyped(host, "u64", LType.U64);
		RegisterActorTyped(host, "isize", LType.Isize);
		RegisterActorTyped(host, "usize", LType.Usize);
		RegisterActorTyped(host, "f32", LType.F32);
		RegisterActorTyped(host, "f64", LType.F64);
		RegisterActorTyped(host, "ptr", LType.Ptr);
		host.RegisterContextual("cyber.actor.stop", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Actors.Stop(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.actor.state", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32((int)vm.Services.Actors.GetState(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.actor.restart", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Actors.Restart(args[0].AsU64()));
		});

		RegisterManagedPayloadTyped(host, "bool", LType.Bool);
		RegisterManagedPayloadTyped(host, "i8", LType.I8);
		RegisterManagedPayloadTyped(host, "i16", LType.I16);
		RegisterManagedPayloadTyped(host, "i32", LType.I32);
		RegisterManagedPayloadTyped(host, "i64", LType.I64);
		RegisterManagedPayloadTyped(host, "u8", LType.U8);
		RegisterManagedPayloadTyped(host, "u16", LType.U16);
		RegisterManagedPayloadTyped(host, "u32", LType.U32);
		RegisterManagedPayloadTyped(host, "u64", LType.U64);
		RegisterManagedPayloadTyped(host, "isize", LType.Isize);
		RegisterManagedPayloadTyped(host, "usize", LType.Usize);
		RegisterManagedPayloadTyped(host, "f32", LType.F32);
		RegisterManagedPayloadTyped(host, "f64", LType.F64);
		RegisterManagedPayloadTyped(host, "ptr", LType.Ptr);
		host.RegisterContextual("cyber.memory.retain", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.ManagedHeap.Retain(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.memory.release", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.ManagedHeap.Release(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.memory.pin", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.ManagedHeap.Pin(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.memory.unpin", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.ManagedHeap.Unpin(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.memory.weak_create", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.ManagedHeap.CreateWeak(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.memory.weak_upgrade", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.ManagedHeap.TryUpgradeWeak(args[0].AsU64(), out var target) ? target : 0UL);
		});
		host.RegisterContextual("cyber.memory.weak_release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.ManagedHeap.ReleaseWeak(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.memory.collect", (vm, _, args) => {
			RequireArgs(args, 0);
			var objectHeap = vm.CollectGarbage();
			var handleHeapCollected = vm.Services.ManagedHeap.Collect(Array.Empty<ulong>());
			var objectHeapCollected = objectHeap.ManagedObjectsBefore - objectHeap.ManagedObjectsAfter;
			return LValue.I32(checked(handleHeapCollected + objectHeapCollected));
		});
		host.RegisterContextual("cyber.memory.live_count", (vm, _, args) => {
			RequireArgs(args, 0);
			var handles = vm.Services.ManagedHeap.GetStatistics().LiveObjects;
			return LValue.I64(checked(handles + vm.Memory.ManagedObjectCount));
		});

		RegisterCollectionTyped(host, "bool", LType.Bool);
		RegisterCollectionTyped(host, "i8", LType.I8);
		RegisterCollectionTyped(host, "i16", LType.I16);
		RegisterCollectionTyped(host, "i32", LType.I32);
		RegisterCollectionTyped(host, "i64", LType.I64);
		RegisterCollectionTyped(host, "u8", LType.U8);
		RegisterCollectionTyped(host, "u16", LType.U16);
		RegisterCollectionTyped(host, "u32", LType.U32);
		RegisterCollectionTyped(host, "u64", LType.U64);
		RegisterCollectionTyped(host, "isize", LType.Isize);
		RegisterCollectionTyped(host, "usize", LType.Usize);
		RegisterCollectionTyped(host, "f32", LType.F32);
		RegisterCollectionTyped(host, "f64", LType.F64);
		RegisterCollectionTyped(host, "ptr", LType.Ptr);
		host.RegisterContextual("cyber.collections.count", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Collections.Count(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.collections.clear", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Collections.Clear(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.collections.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Collections.Release(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.collections.dispose", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Collections.Release(args[0].AsU64());
			return LValue.Void;
		});
		host.RegisterContextual("cyber.collections.list.remove_at", (vm, _, args) => {
			RequireArgs(args, 2);
			vm.Services.Collections.ListRemoveAt(args[0].AsU64(), checked((int)args[1].AsI64()));
			return LValue.Void;
		});

		host.RegisterContextual("cyber.net.tcp.create", (vm, _, args) => {
			RequireArgs(args, 0);
			return LValue.U64(vm.Services.Network.CreateTcp());
		});
		host.RegisterContextual("cyber.net.tcp.connect", (vm, module, args) => {
			RequireArgs(args, 3);
			var hostName = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[1].AsU64());
			return LValue.Bool(vm.Services.Network.TcpConnect(args[0].AsU64(), hostName, checked((int)args[2].AsI64())));
		});
		host.RegisterContextual("cyber.net.tcp.connected", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Network.TcpConnected(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.net.tcp.available", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Network.TcpAvailable(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.net.tcp.send", (vm, _, args) => {
			RequireArgs(args, 3);
			var length = RequireNetworkBufferLength(args[2].AsU64());
			var bytes = vm.Memory.ReadBytes(args[1].AsU64(), length);
			return LValue.I32(vm.Services.Network.TcpSend(args[0].AsU64(), bytes));
		});
		host.RegisterContextual("cyber.net.tcp.send_string", (vm, module, args) => {
			RequireArgs(args, 2);
			var text = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[1].AsU64());
			var bytes = System.Text.Encoding.UTF8.GetBytes(text);
			return LValue.I32(vm.Services.Network.TcpSend(args[0].AsU64(), bytes));
		});
		host.RegisterContextual("cyber.net.tcp.receive", (vm, _, args) => {
			RequireArgs(args, 3);
			var capacity = RequireNetworkBufferLength(args[2].AsU64());
			var bytes = new byte[capacity];
			var count = vm.Services.Network.TcpReceive(args[0].AsU64(), bytes);
			vm.Memory.Write(args[1].AsU64(), bytes.AsSpan(0, count));
			return LValue.I32(count);
		});
		host.RegisterContextual("cyber.net.tcp.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Network.ReleaseTcp(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.net.tcp.dispose", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Network.ReleaseTcp(args[0].AsU64());
			return LValue.Void;
		});

		host.RegisterContextual("cyber.net.udp.create", (vm, _, args) => {
			RequireArgs(args, 0);
			return LValue.U64(vm.Services.Network.CreateUdp());
		});
		host.RegisterContextual("cyber.net.udp.connect", (vm, module, args) => {
			RequireArgs(args, 3);
			var hostName = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[1].AsU64());
			return LValue.Bool(vm.Services.Network.UdpConnect(args[0].AsU64(), hostName, checked((int)args[2].AsI64())));
		});
		host.RegisterContextual("cyber.net.udp.available", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Network.UdpAvailable(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.net.udp.send", (vm, _, args) => {
			RequireArgs(args, 3);
			var length = RequireNetworkBufferLength(args[2].AsU64());
			var bytes = vm.Memory.ReadBytes(args[1].AsU64(), length);
			return LValue.I32(vm.Services.Network.UdpSend(args[0].AsU64(), bytes));
		});
		host.RegisterContextual("cyber.net.udp.send_to", (vm, module, args) => {
			RequireArgs(args, 5);
			var length = checked((int)args[2].AsU64());
			var hostName = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[3].AsU64());
			var bytes = vm.Memory.ReadBytes(args[1].AsU64(), length);
			return LValue.I32(vm.Services.Network.UdpSendTo(args[0].AsU64(), bytes, hostName, checked((int)args[4].AsI64())));
		});
		host.RegisterContextual("cyber.net.udp.receive", (vm, _, args) => {
			RequireArgs(args, 3);
			var capacity = RequireNetworkBufferLength(args[2].AsU64());
			var bytes = new byte[capacity];
			var count = vm.Services.Network.UdpReceive(args[0].AsU64(), bytes);
			vm.Memory.Write(args[1].AsU64(), bytes.AsSpan(0, count));
			return LValue.I32(count);
		});
		host.RegisterContextual("cyber.net.udp.release", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Network.ReleaseUdp(args[0].AsU64()));
		});
		host.RegisterContextual("cyber.net.udp.dispose", (vm, _, args) => {
			RequireArgs(args, 1);
			vm.Services.Network.ReleaseUdp(args[0].AsU64());
			return LValue.Void;
		});

		RegisterNumerics(host);

		host.RegisterContextual("cyber.reflect.type_id", (vm, module, args) => {
			RequireArgs(args, 1);
			var name = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[0].AsU64());
			return LValue.U64(vm.Services.Reflection.GetTypeId(name));
		});
		host.RegisterContextual("cyber.reflect.type_name", (vm, module, args) => {
			RequireArgs(args, 1);
			if (!vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type)) return LValue.Ptr(0);
			return LValue.Ptr(vm.MaterializeHostString(module, type.Name));
		});
		host.RegisterContextual("cyber.reflect.type_kind", (vm, module, args) => {
			RequireArgs(args, 1);
			if (!vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type)) return LValue.Ptr(0);
			return LValue.Ptr(vm.MaterializeHostString(module, type.Kind));
		});
		host.RegisterContextual("cyber.reflect.type_size", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type) ? type.Size : 0);
		});
		host.RegisterContextual("cyber.reflect.type_is_managed", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type) && type.IsManaged);
		});
		host.RegisterContextual("cyber.reflect.type_base", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.U64(vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type) ? type.BaseTypeId : 0UL);
		});
		host.RegisterContextual("cyber.reflect.type_member_count", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type) ? type.Members.Count : 0);
		});
		host.RegisterContextual("cyber.reflect.type_member_at", (vm, _, args) => {
			RequireArgs(args, 2);
			if (!vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type)) return LValue.U64(0);
			var index = checked((int)args[1].AsI64());
			return LValue.U64((uint)index < (uint)type.Members.Count ? type.Members[index].Id : 0UL);
		});
		host.RegisterContextual("cyber.reflect.type_attribute_count", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type) ? (type.Attributes?.Count ?? 0) : 0);
		});
		host.RegisterContextual("cyber.reflect.type_attribute_at", (vm, module, args) => {
			RequireArgs(args, 2);
			if (!vm.Services.Reflection.TryGetType(args[0].AsU64(), out var type)) return LValue.Ptr(0);
			var attributes = type.Attributes ?? Array.Empty<string>();
			var index = checked((int)args[1].AsI64());
			return (uint)index < (uint)attributes.Count ? LValue.Ptr(vm.MaterializeHostString(module, attributes[index])) : LValue.Ptr(0);
		});
		host.RegisterContextual("cyber.reflect.member_name", (vm, module, args) => {
			RequireArgs(args, 1);
			if (!vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member)) return LValue.Ptr(0);
			return LValue.Ptr(vm.MaterializeHostString(module, member.Name));
		});
		host.RegisterContextual("cyber.reflect.member_kind", (vm, module, args) => {
			RequireArgs(args, 1);
			if (!vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member)) return LValue.Ptr(0);
			return LValue.Ptr(vm.MaterializeHostString(module, member.Kind));
		});
		host.RegisterContextual("cyber.reflect.member_signature", (vm, module, args) => {
			RequireArgs(args, 1);
			if (!vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member)) return LValue.Ptr(0);
			return LValue.Ptr(vm.MaterializeHostString(module, member.Signature));
		});
		host.RegisterContextual("cyber.reflect.member_offset", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member) ? member.Offset : -1);
		});
		host.RegisterContextual("cyber.reflect.member_is_public", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.Bool(vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member) && member.IsPublic);
		});
		host.RegisterContextual("cyber.reflect.member_attribute_count", (vm, _, args) => {
			RequireArgs(args, 1);
			return LValue.I32(vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member) ? (member.Attributes?.Count ?? 0) : 0);
		});
		host.RegisterContextual("cyber.reflect.member_attribute_at", (vm, module, args) => {
			RequireArgs(args, 2);
			if (!vm.Services.Reflection.TryGetMember(args[0].AsU64(), out var member)) return LValue.Ptr(0);
			var attributes = member.Attributes ?? Array.Empty<string>();
			var index = checked((int)args[1].AsI64());
			return (uint)index < (uint)attributes.Count ? LValue.Ptr(vm.MaterializeHostString(module, attributes[index])) : LValue.Ptr(0);
		});

		return host;
	}

	private static void RegisterScalarValueMembers(LumineHost host, string suffix, LType type) {
		host.RegisterContextual($"cyber.value.to_string_{suffix}", (vm, module, args) => {
			RequireArgs(args, 1);
			var value = RequireType(args[0], type);
			return LValue.Ptr(vm.MaterializeHostString(module, FormatScalarValue(value, null)));
		});
		host.RegisterContextual($"cyber.value.to_string_format_{suffix}", (vm, module, args) => {
			RequireArgs(args, 2);
			var value = RequireType(args[0], type);
			var format = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[1].AsU64());
			return LValue.Ptr(vm.MaterializeHostString(module, FormatScalarValue(value, format)));
		});
		host.Register($"cyber.value.hash_{suffix}", args => {
			RequireArgs(args, 1);
			var value = RequireType(args[0], type);
			return LValue.I32(ScalarObject(value).GetHashCode());
		});
		host.Register($"cyber.value.equals_{suffix}", args => {
			RequireArgs(args, 2);
			var left = RequireType(args[0], type);
			var right = RequireType(args[1], type);
			return LValue.Bool(Equals(ScalarObject(left), ScalarObject(right)));
		});
		host.Register($"cyber.value.compare_{suffix}", args => {
			RequireArgs(args, 2);
			var left = RequireType(args[0], type);
			var right = RequireType(args[1], type);
			return LValue.I32(((IComparable)ScalarObject(left)).CompareTo(ScalarObject(right)));
		});
	}

	private static object ScalarObject(LValue value) => value.Type switch {
		LType.Bool => value.AsBool(),
		LType.I8 => checked((sbyte)value.AsI64()),
		LType.I16 => checked((short)value.AsI64()),
		LType.I32 => checked((int)value.AsI64()),
		LType.I64 => value.AsI64(),
		LType.U8 => checked((byte)value.AsU64()),
		LType.U16 => checked((ushort)value.AsU64()),
		LType.U32 => checked((uint)value.AsU64()),
		LType.U64 => value.AsU64(),
		LType.Isize => value.AsI64(),
		LType.Usize => value.AsU64(),
		LType.F32 => (float)value.AsF64(),
		LType.F64 => value.AsF64(),
		_ => throw new LumineTrap($"Scalar value operation is not defined for {value.Type}.")
	};

	private static string FormatScalarValue(LValue value, string? format) {
		var boxed = ScalarObject(value);
		if (boxed is bool boolean) return boolean ? "True" : "False";
		if (boxed is IFormattable formattable)
			return formattable.ToString(string.IsNullOrEmpty(format) ? null : format,
				System.Globalization.CultureInfo.InvariantCulture) ?? string.Empty;
		return boxed.ToString() ?? string.Empty;
	}

	private static void RegisterIntegerParsing(LumineHost host, string suffix, LType type) {
		host.RegisterContextual($"cyber.convert.parse_{suffix}", (vm, module, args) => {
			RequireArgs(args, 1);
			var text = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[0].AsU64());
			return TryParseInteger(text, type, out var value)
				? value
				: throw new LumineTrap($"'{text}' is not a valid {suffix} value.");
		});
		host.RegisterContextual($"cyber.convert.try_parse_{suffix}", (vm, module, args) => {
			RequireArgs(args, 2);
			var text = DecodeStandardString(vm.Memory, module.Abi.StringAbi, args[0].AsU64());
			if (!TryParseInteger(text, type, out var value))
				return LValue.Bool(false);
			vm.Memory.Store(args[1].AsU64(), value);
			return LValue.Bool(true);
		});
	}

	private static bool TryParseInteger(string text, LType type, out LValue value) {
		var style = System.Globalization.NumberStyles.Integer;
		var culture = System.Globalization.CultureInfo.InvariantCulture;
		switch (type) {
			case LType.I8 when sbyte.TryParse(text, style, culture, out var i8): value = LValue.I8(i8);
			return true;
			case LType.I16 when short.TryParse(text, style, culture, out var i16): value = LValue.I16(i16);
			return true;
			case LType.I32 when int.TryParse(text, style, culture, out var i32): value = LValue.I32(i32);
			return true;
			case LType.I64 when long.TryParse(text, style, culture, out var i64): value = LValue.I64(i64);
			return true;
			case LType.U8 when byte.TryParse(text, style, culture, out var u8): value = LValue.U8(u8);
			return true;
			case LType.U16 when ushort.TryParse(text, style, culture, out var u16): value = LValue.U16(u16);
			return true;
			case LType.U32 when uint.TryParse(text, style, culture, out var u32): value = LValue.U32(u32);
			return true;
			case LType.U64 when ulong.TryParse(text, style, culture, out var u64): value = LValue.U64(u64);
			return true;
			case LType.Isize when long.TryParse(text, style, culture, out var isize): value = LValue.Isize(isize);
			return true;
			case LType.Usize when ulong.TryParse(text, style, culture, out var usize): value = LValue.Usize(usize);
			return true;
			default:
				value = LValue.Void;
				return false;
		}
	}

	private static void RegisterTaskCompleted(LumineHost host, string name, LType type) {
		host.RegisterContextual(name, (vm, _, args) => {
			RequireArgs(args, 1);
			if (args[0].Type != type) throw new LumineTrap($"{name} expected {type}, got {args[0].Type}.");
			return LValue.U64(vm.Services.Tasks.Completed(args[0]));
		});
	}

	private static void RegisterTaskAwait(LumineHost host, string name, LType type) {
		host.RegisterContextual(name, (vm, _, args) => {
			RequireArgs(args, 1);
			var value = vm.Services.Tasks.Await(args[0].AsU64());
			if (value.Type != type) throw new LumineTrap($"{name} expected task result {type}, got {value.Type}.");
			return value;
		});
	}

	private static void RegisterChannelTyped(LumineHost host, string suffix, LType type) {
		host.RegisterContextual($"cyber.channel.send_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			if (args[1].Type != type) throw new LumineTrap($"Channel send expected {type}, got {args[1].Type}.");
			vm.Services.Channels.Send(args[0].AsU64(), args[1]);
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.channel.try_send_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			if (args[1].Type != type) throw new LumineTrap($"Channel send expected {type}, got {args[1].Type}.");
			return LValue.Bool(vm.Services.Channels.TrySend(args[0].AsU64(), args[1]));
		});
		host.RegisterContextual($"cyber.channel.receive_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			var value = vm.Services.Channels.Receive(args[0].AsU64());
			if (value.Type != type) throw new LumineTrap($"Channel receive expected {type}, got {value.Type}.");
			return value;
		});
	}

	private static void RegisterManagedPayloadTyped(LumineHost host, string suffix, LType type) {
		host.RegisterContextual($"cyber.memory.alloc_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			if (args[0].Type != type) throw new LumineTrap($"Managed allocation expected {type}, got {args[0].Type}.");
			vm.ConsumeAllocation();
			return LValue.U64(vm.Services.ManagedHeap.Allocate(args[0]));
		});
		host.RegisterContextual($"cyber.memory.get_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			var value = vm.Services.ManagedHeap.GetPayload(args[0].AsU64());
			if (value.Type != type) throw new LumineTrap($"Managed payload expected {type}, got {value.Type}.");
			return value;
		});
		host.RegisterContextual($"cyber.memory.set_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			if (args[1].Type != type) throw new LumineTrap($"Managed payload expected {type}, got {args[1].Type}.");
			vm.Services.ManagedHeap.SetPayload(args[0].AsU64(), args[1]);
			return LValue.Void;
		});
	}

	private static void RegisterActorTyped(LumineHost host, string suffix, LType type) {
		host.RegisterContextual($"cyber.actor.tell_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			if (args[1].Type != type) throw new LumineTrap($"Actor tell expected {type}, got {args[1].Type}.");
			vm.Services.Actors.Tell(args[0].AsU64(), args[1]);
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.actor.receive_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			var value = vm.Services.Actors.Receive(args[0].AsU64());
			if (value.Type != type) throw new LumineTrap($"Actor receive expected {type}, got {value.Type}.");
			return value;
		});
	}

	private static void RegisterCollectionTyped(LumineHost host, string suffix, LType type) {
		foreach (var (name, kind) in new[] {
			("list", LumineCollectionKind.List),
			("queue", LumineCollectionKind.Queue),
			("stack", LumineCollectionKind.Stack),
			("hashset", LumineCollectionKind.HashSet),
		}) {
			host.RegisterContextual($"cyber.collections.{name}.create_{suffix}", (vm, _, args) => {
				RequireArgs(args, 0);
				return LValue.U64(vm.Services.Collections.Create(kind, type));
			});
		}

		host.RegisterContextual($"cyber.collections.list.add_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			vm.Services.Collections.ListAdd(args[0].AsU64(), RequireType(args[1], type));
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.collections.list.get_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return vm.Services.Collections.ListGet(args[0].AsU64(), checked((int)args[1].AsI64()));
		});
		host.RegisterContextual($"cyber.collections.list.set_{suffix}", (vm, _, args) => {
			RequireArgs(args, 3);
			vm.Services.Collections.ListSet(args[0].AsU64(), checked((int)args[1].AsI64()), RequireType(args[2], type));
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.collections.list.contains_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.ListContains(args[0].AsU64(), RequireType(args[1], type)));
		});
		host.RegisterContextual($"cyber.collections.list.remove_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.ListRemove(args[0].AsU64(), RequireType(args[1], type)));
		});
		host.RegisterContextual($"cyber.collections.list.index_of_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.I32(vm.Services.Collections.ListIndexOf(args[0].AsU64(), RequireType(args[1], type)));
		});
		host.RegisterContextual($"cyber.collections.list.insert_{suffix}", (vm, _, args) => {
			RequireArgs(args, 3);
			vm.Services.Collections.ListInsert(args[0].AsU64(), checked((int)args[1].AsI64()), RequireType(args[2], type));
			return LValue.Void;
		});

		host.RegisterContextual($"cyber.collections.queue.enqueue_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			vm.Services.Collections.QueueEnqueue(args[0].AsU64(), RequireType(args[1], type));
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.collections.queue.dequeue_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			return vm.Services.Collections.QueueDequeue(args[0].AsU64());
		});
		host.RegisterContextual($"cyber.collections.queue.peek_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			return vm.Services.Collections.QueuePeek(args[0].AsU64());
		});
		host.RegisterContextual($"cyber.collections.queue.contains_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.QueueContains(args[0].AsU64(), RequireType(args[1], type)));
		});

		host.RegisterContextual($"cyber.collections.stack.push_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			vm.Services.Collections.StackPush(args[0].AsU64(), RequireType(args[1], type));
			return LValue.Void;
		});
		host.RegisterContextual($"cyber.collections.stack.pop_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			return vm.Services.Collections.StackPop(args[0].AsU64());
		});
		host.RegisterContextual($"cyber.collections.stack.peek_{suffix}", (vm, _, args) => {
			RequireArgs(args, 1);
			return vm.Services.Collections.StackPeek(args[0].AsU64());
		});
		host.RegisterContextual($"cyber.collections.stack.contains_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.StackContains(args[0].AsU64(), RequireType(args[1], type)));
		});

		host.RegisterContextual($"cyber.collections.hashset.add_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.SetAdd(args[0].AsU64(), RequireType(args[1], type)));
		});
		host.RegisterContextual($"cyber.collections.hashset.remove_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.SetRemove(args[0].AsU64(), RequireType(args[1], type)));
		});
		host.RegisterContextual($"cyber.collections.hashset.contains_{suffix}", (vm, _, args) => {
			RequireArgs(args, 2);
			return LValue.Bool(vm.Services.Collections.SetContains(args[0].AsU64(), RequireType(args[1], type)));
		});
	}

	private static void RegisterNumerics(LumineHost host) {
		host.RegisterContextual("cyber.numerics.vec2.create", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(new System.Numerics.Vector2((float)args[0].AsF64(),
			(float)args[1].AsF64()))); });
		host.RegisterContextual("cyber.numerics.vec3.create", (vm, _, args) => { RequireArgs(args,
			3); return LValue.U64(vm.Services.Numerics.Create(new System.Numerics.Vector3((float)args[0].AsF64(),
			(float)args[1].AsF64(), (float)args[2].AsF64()))); });
		host.RegisterContextual("cyber.numerics.vec4.create", (vm, _, args) => { RequireArgs(args,
			4); return LValue.U64(vm.Services.Numerics.Create(new System.Numerics.Vector4((float)args[0].AsF64(),
			(float)args[1].AsF64(), (float)args[2].AsF64(), (float)args[3].AsF64()))); });
		host.RegisterContextual("cyber.numerics.quat.create", (vm, _, args) => { RequireArgs(args,
			4); return LValue.U64(vm.Services.Numerics.Create(new System.Numerics.Quaternion((float)args[0].AsF64(),
			(float)args[1].AsF64(), (float)args[2].AsF64(), (float)args[3].AsF64()))); });

		RegisterVector2(host);
		RegisterVector3(host);
		RegisterVector4(host);
		RegisterQuaternion(host);
		host.RegisterContextual("cyber.numerics.release", (vm, _, args) => { RequireArgs(args,
			1); return LValue.Bool(vm.Services.Numerics.Release(args[0].AsU64())); });
	}

	private static void RegisterVector2(LumineHost host) {
		host.RegisterContextual("cyber.numerics.vec2.x", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector2(args[0].AsU64()).X); });
		host.RegisterContextual("cyber.numerics.vec2.y", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector2(args[0].AsU64()).Y); });
		host.RegisterContextual("cyber.numerics.vec2.length", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector2(args[0].AsU64()).Length()); });
		host.RegisterContextual("cyber.numerics.vec2.normalize", (vm, _, args) => { RequireArgs(args,
			1); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Vector2.Normalize(vm.Services.Numerics.Vector2(args[0].AsU64())))); });
		host.RegisterContextual("cyber.numerics.vec2.add", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector2(args[0].AsU64()) + vm.Services.Numerics.Vector2(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec2.sub", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector2(args[0].AsU64()) - vm.Services.Numerics.Vector2(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec2.scale", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector2(args[0].AsU64()) * (float)args[1].AsF64())); });
		host.RegisterContextual("cyber.numerics.vec2.dot", (vm, _, args) => { RequireArgs(args,
			2); return LValue.F32(System.Numerics.Vector2.Dot(vm.Services.Numerics.Vector2(args[0].AsU64()),
			vm.Services.Numerics.Vector2(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec2.equals", (vm, _, args) => { RequireArgs(args,
			2); return LValue.Bool(vm.Services.Numerics.Vector2(args[0].AsU64()).Equals(vm.Services.Numerics.Vector2(args[1].AsU64()))); });
	}

	private static void RegisterVector3(LumineHost host) {
		host.RegisterContextual("cyber.numerics.vec3.x", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector3(args[0].AsU64()).X); });
		host.RegisterContextual("cyber.numerics.vec3.y", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector3(args[0].AsU64()).Y); });
		host.RegisterContextual("cyber.numerics.vec3.z", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector3(args[0].AsU64()).Z); });
		host.RegisterContextual("cyber.numerics.vec3.length", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector3(args[0].AsU64()).Length()); });
		host.RegisterContextual("cyber.numerics.vec3.normalize", (vm, _, args) => { RequireArgs(args,
			1); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Vector3.Normalize(vm.Services.Numerics.Vector3(args[0].AsU64())))); });
		host.RegisterContextual("cyber.numerics.vec3.add", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector3(args[0].AsU64()) + vm.Services.Numerics.Vector3(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec3.sub", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector3(args[0].AsU64()) - vm.Services.Numerics.Vector3(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec3.scale", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector3(args[0].AsU64()) * (float)args[1].AsF64())); });
		host.RegisterContextual("cyber.numerics.vec3.dot", (vm, _, args) => { RequireArgs(args,
			2); return LValue.F32(System.Numerics.Vector3.Dot(vm.Services.Numerics.Vector3(args[0].AsU64()),
			vm.Services.Numerics.Vector3(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec3.cross", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Vector3.Cross(vm.Services.Numerics.Vector3(args[0].AsU64()), vm.Services.Numerics.Vector3(args[1].AsU64())))); });
		host.RegisterContextual("cyber.numerics.vec3.equals", (vm, _, args) => { RequireArgs(args,
			2); return LValue.Bool(vm.Services.Numerics.Vector3(args[0].AsU64()).Equals(vm.Services.Numerics.Vector3(args[1].AsU64()))); });
	}

	private static void RegisterVector4(LumineHost host) {
		host.RegisterContextual("cyber.numerics.vec4.x", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector4(args[0].AsU64()).X); });
		host.RegisterContextual("cyber.numerics.vec4.y", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector4(args[0].AsU64()).Y); });
		host.RegisterContextual("cyber.numerics.vec4.z", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector4(args[0].AsU64()).Z); });
		host.RegisterContextual("cyber.numerics.vec4.w", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector4(args[0].AsU64()).W); });
		host.RegisterContextual("cyber.numerics.vec4.length", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Vector4(args[0].AsU64()).Length()); });
		host.RegisterContextual("cyber.numerics.vec4.normalize", (vm, _, args) => { RequireArgs(args,
			1); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Vector4.Normalize(vm.Services.Numerics.Vector4(args[0].AsU64())))); });
		host.RegisterContextual("cyber.numerics.vec4.add", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector4(args[0].AsU64()) + vm.Services.Numerics.Vector4(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec4.sub", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector4(args[0].AsU64()) - vm.Services.Numerics.Vector4(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec4.scale", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(vm.Services.Numerics.Vector4(args[0].AsU64()) * (float)args[1].AsF64())); });
		host.RegisterContextual("cyber.numerics.vec4.dot", (vm, _, args) => { RequireArgs(args,
			2); return LValue.F32(System.Numerics.Vector4.Dot(vm.Services.Numerics.Vector4(args[0].AsU64()),
			vm.Services.Numerics.Vector4(args[1].AsU64()))); });
		host.RegisterContextual("cyber.numerics.vec4.equals", (vm, _, args) => { RequireArgs(args,
			2); return LValue.Bool(vm.Services.Numerics.Vector4(args[0].AsU64()).Equals(vm.Services.Numerics.Vector4(args[1].AsU64()))); });
	}

	private static void RegisterQuaternion(LumineHost host) {
		host.RegisterContextual("cyber.numerics.quat.x", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Quaternion(args[0].AsU64()).X); });
		host.RegisterContextual("cyber.numerics.quat.y", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Quaternion(args[0].AsU64()).Y); });
		host.RegisterContextual("cyber.numerics.quat.z", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Quaternion(args[0].AsU64()).Z); });
		host.RegisterContextual("cyber.numerics.quat.w", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Quaternion(args[0].AsU64()).W); });
		host.RegisterContextual("cyber.numerics.quat.length", (vm, _, args) => { RequireArgs(args,
			1); return LValue.F32(vm.Services.Numerics.Quaternion(args[0].AsU64()).Length()); });
		host.RegisterContextual("cyber.numerics.quat.normalize", (vm, _, args) => { RequireArgs(args,
			1); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Quaternion.Normalize(vm.Services.Numerics.Quaternion(args[0].AsU64())))); });
		host.RegisterContextual("cyber.numerics.quat.multiply", (vm, _, args) => { RequireArgs(args,
			2); return LValue.U64(vm.Services.Numerics.Create(System.Numerics.Quaternion.Multiply(vm.Services.Numerics.Quaternion(args[0].AsU64()), vm.Services.Numerics.Quaternion(args[1].AsU64())))); });
		host.RegisterContextual("cyber.numerics.quat.equals", (vm, _, args) => { RequireArgs(args,
			2); return LValue.Bool(vm.Services.Numerics.Quaternion(args[0].AsU64()).Equals(vm.Services.Numerics.Quaternion(args[1].AsU64()))); });
	}

	private static LValue RequireType(LValue value, LType type) => value.Type == type
		? value
		: throw new LumineTrap($"Host collection expected {type}, got {value.Type}.");

	private static void RegisterAliases(LumineHost host, IEnumerable<string> names, LumineHostFunction function) {
		foreach (var name in names) host.Register(name, function);
	}

	private static void RegisterContextualAliases(LumineHost host, IEnumerable<string> names,
		LumineContextHostFunction function) {
		foreach (var name in names) host.RegisterContextual(name, function);
	}

	private static string DecodeUtf8Text(LumineMemory memory, ulong pointer, ulong length64, string description,
		int maxBytes, bool allowEmpty) {
		if (!allowEmpty && length64 == 0) throw new LumineTrap($"{description} cannot be empty.");
		if (length64 > (ulong)maxBytes) throw new LumineTrap($"{description} exceeds the host UTF-8 limit.");
		if (length64 == 0) return string.Empty;
		var bytes = memory.ReadBytes(pointer, checked((int)length64));
		if (Array.IndexOf(bytes, (byte)0) >= 0) throw new LumineTrap($"{description} cannot contain NUL.");
		try {
			var utf8 = new System.Text.UTF8Encoding(false, true);
			return utf8.GetString(bytes);
		} catch (System.Text.DecoderFallbackException ex) {
			throw new LumineTrap($"{description} is not valid UTF-8: {ex.Message}");
		}
	}

	private static string DecodeUtf8Path(LumineMemory memory, ulong pointer, ulong length64) {
		const int MaxPathBytes = 1024 * 1024;
		if (length64 == 0) throw new LumineTrap("File-system path cannot be empty.");
		if (length64 > MaxPathBytes) throw new LumineTrap("File-system path exceeds the host path limit.");
		var bytes = memory.ReadBytes(pointer, checked((int)length64));
		if (Array.IndexOf(bytes, (byte)0) >= 0) throw new LumineTrap("File-system path cannot contain NUL.");
		try {
			var utf8 = new System.Text.UTF8Encoding(false, true);
			return utf8.GetString(bytes);
		} catch (System.Text.DecoderFallbackException ex) {
			throw new LumineTrap($"File-system path is not valid UTF-8: {ex.Message}");
		}
	}

	public static string DecodeStandardString(LumineMemory memory, string stringAbi, ulong objectPtr) {
		if (objectPtr == 0) return string.Empty;
		var data = memory.Load(objectPtr, LType.Ptr).AsU64();
		var length = memory.Load(checked(objectPtr + 8), LType.Usize).AsU64();
		if (length > int.MaxValue) throw new LumineTrap("String is too large to print.");

		if (stringAbi.Contains("ascii", StringComparison.OrdinalIgnoreCase)) {
			var chars = new char[(int)length];
			for (var i = 0; i < chars.Length; i++)
				chars[i] = (char)memory.Load(checked(data + (ulong)i), LType.U8).AsU64();
			return new string(chars);
		}

		if (stringAbi.Contains("utf8", StringComparison.OrdinalIgnoreCase)) {
			var bytes = new byte[(int)length];
			for (var i = 0; i < bytes.Length; i++)
				bytes[i] = checked((byte)memory.Load(checked(data + (ulong)i), LType.U8).AsU64());
			return System.Text.Encoding.UTF8.GetString(bytes);
		}

		if (stringAbi.Contains("utf16", StringComparison.OrdinalIgnoreCase)) {
			var chars = new char[(int)length];
			for (var i = 0; i < chars.Length; i++)
				chars[i] = (char)memory.Load(checked(data + ((ulong)i * 2)), LType.U16).AsU64();
			return new string(chars);
		}

		if (stringAbi.Contains("utf32", StringComparison.OrdinalIgnoreCase)) {
			var builder = new System.Text.StringBuilder();
			for (var i = 0; i < (int)length; i++) {
				var scalar = checked((int)memory.Load(checked(data + ((ulong)i * 4)), LType.U32).AsU64());
				builder.Append(char.ConvertFromUtf32(scalar));
			}
			return builder.ToString();
		}

		throw new LumineTrap($"Host string output does not understand String ABI '{stringAbi}'.");
	}

	private static int RequireNetworkBufferLength(ulong length) {
		const int maxNetworkBufferBytes = 16 * 1024 * 1024;
		if (length > maxNetworkBufferBytes)
			throw new LumineTrap($"Network buffer length {length} exceeds the {maxNetworkBufferBytes}-byte host-call limit.");
		return checked((int)length);
	}

	private static void RequireArgs(ReadOnlySpan<LValue> args, int count) {
		if (args.Length != count)
			throw new LumineTrap($"Host function expected {count} arguments, got {args.Length}.");
	}
}
