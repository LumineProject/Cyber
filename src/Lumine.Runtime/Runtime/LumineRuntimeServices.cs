using System.Collections.Concurrent;
using System.Diagnostics;

namespace Lumine;

public enum LumineTaskState : int {
	Pending = 0,
	Succeeded = 1,
	Faulted = 2,
	Cancelled = 3,
}

/// <summary>
/// Runtime services introduced by Cyber 0.1.0.  Handles are process-local opaque u64 values;
/// zero is always invalid.  The services deliberately live per VM so separate Lumine load
/// contexts do not leak tasks/channels/managed handles into each other.
/// </summary>
public sealed class LumineRuntimeServices : IDisposable {
	private int _disposed;

	public LumineRuntimeServices(int? workerCount = null) {
		Workers = new LumineWorkerPool(workerCount ?? Math.Max(1, Environment.ProcessorCount));
		Tasks = new LumineTaskService(Workers);
		Threads = new LumineThreadService();
		Channels = new LumineChannelService();
		Actors = new LumineActorService(Channels, Workers);
		ManagedHeap = new LumineManagedHeap();
		Collections = new LumineCollectionService();
		Network = new LumineNetworkService();
		Numerics = new LumineNumericsService();
		Reflection = new LumineReflectionRegistry();
	}

	public LumineWorkerPool Workers { get; }
	public LumineTaskService Tasks { get; }
	public LumineThreadService Threads { get; }
	public LumineChannelService Channels { get; }
	public LumineActorService Actors { get; }
	public LumineManagedHeap ManagedHeap { get; }
	public LumineCollectionService Collections { get; }
	public LumineNetworkService Network { get; }
	public LumineNumericsService Numerics { get; }
	public LumineReflectionRegistry Reflection { get; }

	/// <summary>Snapshots VM pointers retained by host-side runtime services so the object GC cannot reclaim them.</summary>
	internal ulong[] SnapshotManagedObjectRoots() {
		var roots = new List<ulong>();
		roots.AddRange(Tasks.SnapshotPointerRoots());
		roots.AddRange(Channels.SnapshotPointerRoots());
		roots.AddRange(ManagedHeap.SnapshotPointerRoots());
		roots.AddRange(Collections.SnapshotPointerRoots());
		return roots.ToArray();
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		Actors.Dispose();
		Network.Dispose();
		Collections.Dispose();
		Numerics.Dispose();
		Threads.Dispose();
		Tasks.Dispose();
		Workers.Dispose();
		ManagedHeap.Dispose();
	}
}

/// <summary>Bounded-by-workers FIFO scheduler used by Task and Actor runtime services.</summary>
public sealed class LumineWorkerPool : IDisposable {
	private readonly ConcurrentQueue<Action> _queue = new();
	private readonly SemaphoreSlim _ready = new(0);
	private readonly CancellationTokenSource _shutdown = new();
	private readonly Thread[] _workers;
	private int _disposed;
	private long _queued;
	private long _completed;

	public LumineWorkerPool(int workerCount) {
		if (workerCount <= 0) throw new ArgumentOutOfRangeException(nameof(workerCount));
		_workers = new Thread[workerCount];
		for (var i = 0; i < _workers.Length; i++) {
			var index = i;
			_workers[i] = new Thread(() => WorkerLoop(index)) {
				IsBackground = true,
				Name = $"Lumine Worker {index}",
			};
			_workers[i].Start();
		}
	}

	public int WorkerCount => _workers.Length;
	public long QueuedWorkItems => Interlocked.Read(ref _queued);
	public long CompletedWorkItems => Interlocked.Read(ref _completed);

	public void Queue(Action action) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		ArgumentNullException.ThrowIfNull(action);
		_queue.Enqueue(action);
		Interlocked.Increment(ref _queued);
		_ready.Release();
	}

	private void WorkerLoop(int _) {
		var token = _shutdown.Token;
		while (!token.IsCancellationRequested) {
			try {
				_ready.Wait(token);
			} catch (OperationCanceledException) {
				break;
			}

			while (_queue.TryDequeue(out var action)) {
				try {
					action();
				}
				catch { /* work owners receive faults through their own completion source */ }
				finally {
					Interlocked.Increment(ref _completed);
				}
				if (token.IsCancellationRequested) break;
			}
		}
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		_shutdown.Cancel();
		try {
			_ready.Release(_workers.Length); } catch (SemaphoreFullException) {
		}
		foreach (var worker in _workers)
			if (worker.IsAlive) worker.Join(millisecondsTimeout: 2000);
		_shutdown.Dispose();
		_ready.Dispose();
	}
}

public sealed class LumineTaskService : IDisposable {
	private sealed class Entry {
		public required ulong Handle { get; init; }
		public required TaskCompletionSource<LValue> Completion { get; init; }
		public required CancellationTokenSource Cancellation { get; init; }
	}

	private readonly ConcurrentDictionary<ulong, Entry> _entries = new();
	private readonly LumineWorkerPool _workers;
	private long _nextHandle;
	private int _disposed;

	internal LumineTaskService(LumineWorkerPool workers) => _workers = workers;

	public ulong Completed(LValue value) {
		var entry = CreateEntry();
		entry.Completion.TrySetResult(value);
		return entry.Handle;
	}

	public ulong Faulted(Exception error) {
		ArgumentNullException.ThrowIfNull(error);
		var entry = CreateEntry();
		entry.Completion.TrySetException(error);
		return entry.Handle;
	}

	public ulong Delay(int milliseconds) {
		if (milliseconds < 0) throw new ArgumentOutOfRangeException(nameof(milliseconds));
		var entry = CreateEntry();
		_ = CompleteDelayAsync(entry, milliseconds);
		return entry.Handle;
	}

	public ulong Run(Func<CancellationToken, LValue> work) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		ArgumentNullException.ThrowIfNull(work);
		var entry = CreateEntry();
		_workers.Queue(() => {
			try {
				entry.Cancellation.Token.ThrowIfCancellationRequested();
				var result = work(entry.Cancellation.Token);
				entry.Completion.TrySetResult(result);
			}
			catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested) {
				entry.Completion.TrySetCanceled(entry.Cancellation.Token);
			}
			catch (Exception ex) {
				entry.Completion.TrySetException(ex);
			}
		});
		return entry.Handle;
	}

	public ulong WhenAll(params ulong[] handles) {
		ArgumentNullException.ThrowIfNull(handles);
		var snapshot = handles.Select(Get).ToArray();
		var result = CreateEntry();
		_ = CompleteWhenAllAsync(result, snapshot);
		return result.Handle;
	}

	public ulong WhenAny(params ulong[] handles) {
		ArgumentNullException.ThrowIfNull(handles);
		if (handles.Length == 0) throw new ArgumentException("whenAny requires at least one task.", nameof(handles));
		var snapshot = handles.Select(handle => (handle, entry: Get(handle))).ToArray();
		var result = CreateEntry();
		_ = CompleteWhenAnyAsync(result, snapshot);
		return result.Handle;
	}

	public LValue Await(ulong handle) => Get(handle).Completion.Task.GetAwaiter().GetResult();

	public bool TryGetResult(ulong handle, out LValue value) {
		var task = Get(handle).Completion.Task;
		if (task.Status == TaskStatus.RanToCompletion) {
			value = task.Result;
			return true;
		}
		value = LValue.Void;
		return false;
	}

	public LumineTaskState GetState(ulong handle) {
		var task = Get(handle).Completion.Task;
		if (!task.IsCompleted) return LumineTaskState.Pending;
		if (task.IsCanceled) return LumineTaskState.Cancelled;
		if (task.IsFaulted) return LumineTaskState.Faulted;
		return LumineTaskState.Succeeded;
	}

	public bool Cancel(ulong handle) {
		var entry = Get(handle);
		if (entry.Completion.Task.IsCompleted) return false;
		entry.Cancellation.Cancel();
		entry.Completion.TrySetCanceled(entry.Cancellation.Token);
		return true;
	}

	public bool Release(ulong handle) {
		if (!_entries.TryRemove(handle, out var entry)) return false;
		entry.Cancellation.Dispose();
		return true;
	}

	private Entry CreateEntry() {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		var entry = new Entry {
			Handle = handle,
			Completion = new TaskCompletionSource<LValue>(TaskCreationOptions.RunContinuationsAsynchronously),
			Cancellation = new CancellationTokenSource(),
		};
		if (!_entries.TryAdd(handle, entry)) throw new InvalidOperationException("Task handle collision.");
		return entry;
	}

	private Entry Get(ulong handle) {
		if (handle == 0 || !_entries.TryGetValue(handle, out var entry))
			throw new LumineTrap($"Invalid Task handle {handle}.");
		return entry;
	}

	private static async Task CompleteDelayAsync(Entry entry, int milliseconds) {
		try {
			await Task.Delay(milliseconds, entry.Cancellation.Token).ConfigureAwait(false);
			entry.Completion.TrySetResult(LValue.Void);
		} catch (OperationCanceledException) when (entry.Cancellation.IsCancellationRequested) {
			entry.Completion.TrySetCanceled(entry.Cancellation.Token);
		}
	}

	private static async Task CompleteWhenAllAsync(Entry result, Entry[] entries) {
		try {
			await Task.WhenAll(entries.Select(entry => entry.Completion.Task)).ConfigureAwait(false);
			result.Completion.TrySetResult(LValue.Void);
		} catch (OperationCanceledException) {
			result.Completion.TrySetCanceled(result.Cancellation.Token);
		} catch (Exception ex) {
			result.Completion.TrySetException(ex);
		}
	}

	private static async Task CompleteWhenAnyAsync(Entry result, (ulong handle, Entry entry)[] entries) {
		try {
			var completed = await Task.WhenAny(entries.Select(x => x.entry.Completion.Task)).ConfigureAwait(false);
			var pair = entries.First(x => ReferenceEquals(x.entry.Completion.Task, completed));
			result.Completion.TrySetResult(LValue.U64(pair.handle));
		} catch (Exception ex) {
			result.Completion.TrySetException(ex);
		}
	}

	internal ulong[] SnapshotPointerRoots() {
		var roots = new List<ulong>();
		foreach (var entry in _entries.Values) {
			var task = entry.Completion.Task;
			if (task.Status != TaskStatus.RanToCompletion) continue;
			var value = task.Result;
			if (value.Type == LType.Ptr && value.Bits != 0) roots.Add(value.Bits);
		}
		return roots.ToArray();
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		foreach (var entry in _entries.Values) {
			entry.Cancellation.Cancel();
			entry.Completion.TrySetCanceled(entry.Cancellation.Token);
			entry.Cancellation.Dispose();
		}
		_entries.Clear();
	}
}

public sealed class LumineThreadService : IDisposable {
	private sealed class Entry {
		public required ulong Handle { get; init; }
		public required Thread Thread { get; init; }
		public Exception? Fault;
	}

	private readonly ConcurrentDictionary<ulong, Entry> _threads = new();
	private long _nextHandle;
	private int _disposed;

	public ulong Start(Action action, string? name = null, bool background = true) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		ArgumentNullException.ThrowIfNull(action);
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		Entry? entry = null;
		var thread = new Thread(() => {
			try { action(); }
			catch (Exception ex) { if (entry is not null) entry.Fault = ex; }
		}) {
			IsBackground = background,
			Name = string.IsNullOrWhiteSpace(name) ? $"Lumine Thread {handle}" : name,
		};
		entry = new Entry { Handle = handle, Thread = thread };
		if (!_threads.TryAdd(handle, entry)) throw new InvalidOperationException("Thread handle collision.");
		thread.Start();
		return handle;
	}

	public void Join(ulong handle, int timeoutMilliseconds = Timeout.Infinite) {
		var entry = Get(handle);
		if (!entry.Thread.Join(timeoutMilliseconds))
			throw new TimeoutException($"Thread {handle} did not terminate within the requested timeout.");
		if (entry.Fault is not null)
			throw new LumineTrap($"Thread {handle} failed: {entry.Fault.Message}", entry.Fault);
	}

	public bool IsAlive(ulong handle) => Get(handle).Thread.IsAlive;
	public bool Release(ulong handle) => _threads.TryRemove(handle, out _);
	public static int CurrentManagedThreadId => Environment.CurrentManagedThreadId;
	public static void Sleep(int milliseconds) => Thread.Sleep(milliseconds);
	public static void Yield() => Thread.Yield();

	private Entry Get(ulong handle) {
		if (handle == 0 || !_threads.TryGetValue(handle, out var entry))
			throw new LumineTrap($"Invalid Thread handle {handle}.");
		return entry;
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		foreach (var entry in _threads.Values)
			if (entry.Thread.IsAlive && !entry.Thread.IsBackground)
				entry.Thread.Join(millisecondsTimeout: 1000);
		_threads.Clear();
	}
}

public sealed class LumineChannelService {
	private sealed class Entry : IDisposable {
		public required ulong Handle { get; init; }
		public required int Capacity { get; init; }
		public readonly ConcurrentQueue<LValue> Queue = new();
		public readonly SemaphoreSlim Items = new(0);
		public SemaphoreSlim? Slots;
		public int Closed;

		public void Dispose() {
			Items.Dispose();
			Slots?.Dispose();
		}
	}

	private readonly ConcurrentDictionary<ulong, Entry> _channels = new();
	private long _nextHandle;

	public ulong Create(int capacity = 0) {
		if (capacity < 0) throw new ArgumentOutOfRangeException(nameof(capacity));
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		var entry = new Entry { Handle = handle, Capacity = capacity };
		if (capacity > 0) entry.Slots = new SemaphoreSlim(capacity, capacity);
		if (!_channels.TryAdd(handle, entry)) throw new InvalidOperationException("Channel handle collision.");
		return handle;
	}

	public void Send(ulong handle, LValue value, CancellationToken cancellationToken = default) {
		var entry = Get(handle);
		ThrowIfClosed(entry);
		entry.Slots?.Wait(cancellationToken);
		try {
			ThrowIfClosed(entry);
			entry.Queue.Enqueue(value);
			entry.Items.Release();
		} catch {
			entry.Slots?.Release();
			throw;
		}
	}

	public bool TrySend(ulong handle, LValue value) {
		var entry = Get(handle);
		if (Volatile.Read(ref entry.Closed) != 0) return false;
		if (entry.Slots is not null && !entry.Slots.Wait(0)) return false;
		if (Volatile.Read(ref entry.Closed) != 0) {
			entry.Slots?.Release();
			return false;
		}
		entry.Queue.Enqueue(value);
		entry.Items.Release();
		return true;
	}

	public LValue Receive(ulong handle, CancellationToken cancellationToken = default) {
		var entry = Get(handle);
		while (true) {
			if (entry.Queue.TryDequeue(out var value)) {
				entry.Slots?.Release();
				return value;
			}
			if (Volatile.Read(ref entry.Closed) != 0)
				throw new LumineTrap($"Channel {handle} is closed and drained.");
			entry.Items.Wait(cancellationToken);
		}
	}

	public bool TryReceive(ulong handle, out LValue value) {
		var entry = Get(handle);
		if (!entry.Queue.TryDequeue(out value)) return false;
		entry.Slots?.Release();
		return true;
	}

	public bool Close(ulong handle) {
		var entry = Get(handle);
		if (Interlocked.Exchange(ref entry.Closed, 1) != 0) return false;
		// Wake one synchronous receiver so it can observe the closed state.
		try {
			entry.Items.Release(); } catch (SemaphoreFullException) {
		}
		return true;
	}

	public bool IsClosed(ulong handle) => Volatile.Read(ref Get(handle).Closed) != 0;
	public int Count(ulong handle) => Get(handle).Queue.Count;

	internal ulong[] SnapshotPointerRoots() => _channels.Values
		.SelectMany(entry => entry.Queue)
		.Where(value => value.Type == LType.Ptr && value.Bits != 0)
		.Select(value => value.Bits)
		.ToArray();

	public bool Release(ulong handle) {
		if (!_channels.TryRemove(handle, out var entry)) return false;
		entry.Dispose();
		return true;
	}

	private Entry Get(ulong handle) {
		if (handle == 0 || !_channels.TryGetValue(handle, out var entry))
			throw new LumineTrap($"Invalid Channel handle {handle}.");
		return entry;
	}

	private static void ThrowIfClosed(Entry entry) {
		if (Volatile.Read(ref entry.Closed) != 0)
			throw new LumineTrap($"Channel {entry.Handle} is closed.");
	}
}

public enum LumineActorState : int { Running = 0, Stopped = 1, Faulted = 2 }

public sealed class LumineActorService : IDisposable {
	private sealed class Entry {
		public required ulong Handle { get; init; }
		public required ulong Mailbox { get; init; }
		public Func<LValue, LValue?>? Handler;
		public volatile LumineActorState State;
		public Exception? Fault;
	}

	private readonly ConcurrentDictionary<ulong, Entry> _actors = new();
	private readonly LumineChannelService _channels;
	private readonly LumineWorkerPool _workers;
	private long _nextHandle;
	private int _disposed;

	internal LumineActorService(LumineChannelService channels, LumineWorkerPool workers) {
		_channels = channels;
		_workers = workers;
	}

	public ulong CreateMailboxActor(int capacity = 0, Func<LValue, LValue?>? handler = null) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		var entry = new Entry {
			Handle = handle,
			Mailbox = _channels.Create(capacity),
			Handler = handler,
			State = LumineActorState.Running,
		};
		if (!_actors.TryAdd(handle, entry)) throw new InvalidOperationException("Actor handle collision.");
		if (handler is not null) _workers.Queue(() => Pump(entry));
		return handle;
	}

	public void Tell(ulong handle, LValue message) => _channels.Send(GetRunning(handle).Mailbox, message);
	public bool TryTell(ulong handle, LValue message) => _channels.TrySend(GetRunning(handle).Mailbox, message);
	public LValue Receive(ulong handle) => _channels.Receive(GetRunning(handle).Mailbox);
	public LumineActorState GetState(ulong handle) => Get(handle).State;

	public void Stop(ulong handle) {
		var entry = Get(handle);
		entry.State = LumineActorState.Stopped;
		_channels.Close(entry.Mailbox);
	}

	public bool Restart(ulong handle) {
		var entry = Get(handle);
		if (entry.Handler is null) return false;
		if (entry.State == LumineActorState.Running) return true;
		entry.Fault = null;
		entry.State = LumineActorState.Running;
		_workers.Queue(() => Pump(entry));
		return true;
	}

	private void Pump(Entry entry) {
		try {
			while (entry.State == LumineActorState.Running) {
				var message = _channels.Receive(entry.Mailbox);
				entry.Handler?.Invoke(message);
			}
		} catch (Exception ex) {
			if (entry.State == LumineActorState.Stopped) return;
			entry.Fault = ex;
			entry.State = LumineActorState.Faulted;
		}
	}

	private Entry GetRunning(ulong handle) {
		var entry = Get(handle);
		if (entry.State != LumineActorState.Running)
			throw new LumineTrap($"Actor {handle} is {entry.State}.");
		return entry;
	}

	private Entry Get(ulong handle) {
		if (handle == 0 || !_actors.TryGetValue(handle, out var entry))
			throw new LumineTrap($"Invalid Actor handle {handle}.");
		return entry;
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		foreach (var actor in _actors.Values) {
			actor.State = LumineActorState.Stopped;
			try {
				_channels.Close(actor.Mailbox); } catch (LumineTrap) {
			}
			_channels.Release(actor.Mailbox);
		}
		_actors.Clear();
	}
}

public sealed record LumineHeapStatistics(
	long AllocatedObjects,
	long LiveObjects,
	long Collections,
	long FinalizedObjects,
	long WeakHandles);

/// <summary>
/// Handle-based managed heap used by the 0.9 runtime ABI. It supplies both tracing and ARC
/// primitives so the compiler can choose a mode without exposing CLR object references.
/// </summary>
public sealed class LumineManagedHeap : IDisposable {
	private sealed class ManagedObject {
		public required ulong Handle { get; init; }
		public required LValue Payload { get; set; }
		public HashSet<ulong> References { get; } = [];
		public Action<LValue>? Finalizer;
		public long RefCount;
		public int PinCount;
		public bool Finalized;
	}

	private readonly object _gate = new();
	private readonly Dictionary<ulong, ManagedObject> _objects = [];
	private readonly Dictionary<ulong, ulong> _weakTargets = [];
	private long _nextObject;
	private long _nextWeak;
	private long _allocated;
	private long _collections;
	private long _finalized;
	private int _disposed;

	public ulong Allocate(LValue payload, IEnumerable<ulong>? references = null, Action<LValue>? finalizer = null) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		lock (_gate) {
			var handle = checked((ulong)++_nextObject);
			var obj = new ManagedObject { Handle = handle, Payload = payload, Finalizer = finalizer };
			if (references is not null) {
				foreach (var reference in references) {
					if (reference == 0) continue;
					RequireObject(reference);
					obj.References.Add(reference);
				}
			}
			_objects.Add(handle, obj);
			_allocated++;
			return handle;
		}
	}

	public LValue GetPayload(ulong handle) {
		lock (_gate) return RequireObject(handle).Payload;
	}

	public void SetPayload(ulong handle, LValue payload) {
		lock (_gate) RequireObject(handle).Payload = payload;
	}

	public void SetReferences(ulong handle, IEnumerable<ulong> references) {
		ArgumentNullException.ThrowIfNull(references);
		lock (_gate) {
			var obj = RequireObject(handle);
			var next = new HashSet<ulong>();
			foreach (var reference in references) {
				if (reference == 0) continue;
				RequireObject(reference);
				next.Add(reference);
			}
			obj.References.Clear();
			obj.References.UnionWith(next);
		}
	}

	public void Retain(ulong handle) {
		lock (_gate) checked {
			RequireObject(handle).RefCount++;
		}
	}

	public void Release(ulong handle) {
		lock (_gate) {
			var obj = RequireObject(handle);
			if (obj.RefCount <= 0) throw new LumineTrap($"ARC over-release for managed handle {handle}.");
			obj.RefCount--;
			if (obj.RefCount == 0 && obj.PinCount == 0)
				DestroyArcObject(obj, new HashSet<ulong>());
		}
	}

	public void Pin(ulong handle) {
		lock (_gate) checked {
			RequireObject(handle).PinCount++;
		}
	}

	public void Unpin(ulong handle) {
		lock (_gate) {
			var obj = RequireObject(handle);
			if (obj.PinCount <= 0) throw new LumineTrap($"Managed handle {handle} is not pinned.");
			obj.PinCount--;
		}
	}

	public ulong CreateWeak(ulong target) {
		lock (_gate) {
			RequireObject(target);
			// High-bit namespace prevents accidental collision with object handles in diagnostics.
			var weak = 0x8000_0000_0000_0000UL | checked((ulong)++_nextWeak);
			_weakTargets.Add(weak, target);
			return weak;
		}
	}

	public bool TryUpgradeWeak(ulong weakHandle, out ulong target) {
		lock (_gate) {
			if (_weakTargets.TryGetValue(weakHandle, out target) && _objects.ContainsKey(target)) return true;
			target = 0;
			return false;
		}
	}

	public bool ReleaseWeak(ulong weakHandle) {
		lock (_gate) return _weakTargets.Remove(weakHandle);
	}

	public int Collect(IEnumerable<ulong> roots) {
		ArgumentNullException.ThrowIfNull(roots);
		lock (_gate) {
			var marked = new HashSet<ulong>();
			var pending = new Stack<ulong>();
			foreach (var root in roots)
				if (root != 0 && _objects.ContainsKey(root)) pending.Push(root);
			foreach (var obj in _objects.Values)
				if (obj.PinCount > 0 || obj.RefCount > 0) pending.Push(obj.Handle);

			while (pending.Count != 0) {
				var handle = pending.Pop();
				if (!marked.Add(handle) || !_objects.TryGetValue(handle, out var obj)) continue;
				foreach (var reference in obj.References)
					if (reference != 0) pending.Push(reference);
			}

			var unreachable = _objects.Values.Where(obj => !marked.Contains(obj.Handle)).ToArray();
			foreach (var obj in unreachable) FinalizeOnce(obj);
			foreach (var obj in unreachable) _objects.Remove(obj.Handle);
			ClearDeadWeakTargets();
			_collections++;
			return unreachable.Length;
		}
	}

	internal ulong[] SnapshotPointerRoots() {
		lock (_gate)
			return _objects.Values
				.Select(obj => obj.Payload)
				.Where(value => value.Type == LType.Ptr && value.Bits != 0)
				.Select(value => value.Bits)
				.ToArray();
	}

	public LumineHeapStatistics GetStatistics() {
		lock (_gate)
			return new LumineHeapStatistics(_allocated, _objects.Count, _collections, _finalized, _weakTargets.Count);
	}

	private void DestroyArcObject(ManagedObject obj, HashSet<ulong> destroying) {
		if (!destroying.Add(obj.Handle)) return;
		FinalizeOnce(obj);
		_objects.Remove(obj.Handle);
		foreach (var childHandle in obj.References) {
			if (!_objects.TryGetValue(childHandle, out var child) || child.RefCount <= 0) continue;
			child.RefCount--;
			if (child.RefCount == 0 && child.PinCount == 0) DestroyArcObject(child, destroying);
		}
		ClearDeadWeakTargets();
	}

	private void FinalizeOnce(ManagedObject obj) {
		if (obj.Finalized) return;
		obj.Finalized = true;
		if (obj.Finalizer is null) return;
		try {
			obj.Finalizer(obj.Payload);
		} finally {
			_finalized++;
		}
	}

	private void ClearDeadWeakTargets() {
		foreach (var weak in _weakTargets.Where(pair => !_objects.ContainsKey(pair.Value)).Select(pair => pair.Key).ToArray())
			_weakTargets.Remove(weak);
	}

	private ManagedObject RequireObject(ulong handle) {
		if (handle == 0 || !_objects.TryGetValue(handle, out var obj))
			throw new LumineTrap($"Invalid managed object handle {handle}.");
		return obj;
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		lock (_gate) {
			foreach (var obj in _objects.Values.ToArray()) FinalizeOnce(obj);
			_objects.Clear();
			_weakTargets.Clear();
		}
	}
}

public sealed record LumineMemberDescriptor(
	ulong Id,
	string Name,
	string Kind,
	string Signature,
	bool IsPublic,
	int Offset = -1,
	IReadOnlyList<string>? Attributes = null);

public sealed record LumineTypeDescriptor(
	ulong Id,
	string Name,
	string Kind,
	IReadOnlyList<LumineMemberDescriptor> Members,
	int Size = 0,
	ulong BaseTypeId = 0,
	bool IsManaged = false,
	IReadOnlyList<string>? Attributes = null);

public sealed class LumineReflectionRegistry {
	private readonly ConcurrentDictionary<ulong, LumineTypeDescriptor> _byId = new();
	private readonly ConcurrentDictionary<string, ulong> _byName = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<ulong, LumineMemberDescriptor> _membersById = new();

	public ulong RegisterType(string name, string kind, IEnumerable<LumineMemberDescriptor>? members = null,
		int size = 0, ulong baseTypeId = 0, bool isManaged = false, IEnumerable<string>? attributes = null) {
		if (string.IsNullOrWhiteSpace(name)) throw new ArgumentException("Type name is required.", nameof(name));
		var id = StableId(name);
		return RegisterType(new LumineTypeDescriptor(
			id, name, kind, members?.ToArray() ?? Array.Empty<LumineMemberDescriptor>(),
			size, baseTypeId, isManaged, attributes?.ToArray() ?? Array.Empty<string>()));
	}

	public ulong RegisterType(LumineTypeDescriptor descriptor) {
		ArgumentNullException.ThrowIfNull(descriptor);
		if (string.IsNullOrWhiteSpace(descriptor.Name)) throw new ArgumentException("Type name is required.",
			nameof(descriptor));
		_byId[descriptor.Id] = descriptor;
		_byName[descriptor.Name] = descriptor.Id;
		foreach (var member in descriptor.Members) _membersById[member.Id] = member;
		return descriptor.Id;
	}

	public IReadOnlyList<LumineTypeDescriptor> Types => _byId.Values.OrderBy(type => type.Name,
		StringComparer.Ordinal).ToArray();

	public bool IsAssignableTo(ulong typeId, ulong baseTypeId) {
		if (typeId == 0 || baseTypeId == 0) return false;
		var seen = new HashSet<ulong>();
		for (var current = typeId; current != 0 && seen.Add(current);) {
			if (current == baseTypeId) return true;
			if (!_byId.TryGetValue(current, out var descriptor)) return false;
			current = descriptor.BaseTypeId;
		}
		return false;
	}

	public bool IsAssignableTo(ulong typeId, string baseTypeName) =>
		_byName.TryGetValue(baseTypeName, out var baseTypeId) && IsAssignableTo(typeId, baseTypeId);

	public IReadOnlyList<LumineTypeDescriptor> FindDerivedTypes(string baseTypeName) =>
		_byName.TryGetValue(baseTypeName, out var baseTypeId)
			? _byId.Values.Where(type => type.Id != baseTypeId && IsAssignableTo(type.Id,
				baseTypeId)).OrderBy(type => type.Name, StringComparer.Ordinal).ToArray()
			: Array.Empty<LumineTypeDescriptor>();

	public ulong GetTypeId(string name) => _byName.TryGetValue(name, out var id) ? id : StableId(name);
	public bool TryGetType(ulong id, out LumineTypeDescriptor descriptor) => _byId.TryGetValue(id, out descriptor!);
	public bool TryGetMember(ulong id, out LumineMemberDescriptor descriptor) => _membersById.TryGetValue(id,
		out descriptor!);

	public bool TryGetType(string name, out LumineTypeDescriptor descriptor) {
		if (_byName.TryGetValue(name, out var id) && _byId.TryGetValue(id, out var resolved)) {
			descriptor = resolved;
			return true;
		}

		descriptor = null!;
		return false;
	}

	public static ulong StableId(string text) {
		// FNV-1a 64 is deterministic across runtimes/processes and sufficient as a stable ABI key.
		const ulong offset = 14695981039346656037UL;
		const ulong prime = 1099511628211UL;
		var hash = offset;
		foreach (var b in System.Text.Encoding.UTF8.GetBytes(text)) {
			hash ^= b;
			hash *= prime;
		}
		return hash == 0 ? 1UL : hash;
	}
}
