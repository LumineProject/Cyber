using System.Collections.Concurrent;
using System.Numerics;

namespace Lumine;

public enum LumineNumericsKind : int { Vector2, Vector3, Vector4, Quaternion }

/// <summary>Per-VM immutable numeric-value handles backing the first System.Numerics surface.</summary>
public sealed class LumineNumericsService : IDisposable {
	private sealed record Entry(LumineNumericsKind Kind, object Value);
	private readonly ConcurrentDictionary<ulong, Entry> _entries = new();
	private long _nextHandle;
	private int _disposed;

	public ulong Create(Vector2 value) => Add(LumineNumericsKind.Vector2, value);
	public ulong Create(Vector3 value) => Add(LumineNumericsKind.Vector3, value);
	public ulong Create(Vector4 value) => Add(LumineNumericsKind.Vector4, value);
	public ulong Create(Quaternion value) => Add(LumineNumericsKind.Quaternion, value);

	public Vector2 Vector2(ulong handle) => Get<Vector2>(handle, LumineNumericsKind.Vector2);
	public Vector3 Vector3(ulong handle) => Get<Vector3>(handle, LumineNumericsKind.Vector3);
	public Vector4 Vector4(ulong handle) => Get<Vector4>(handle, LumineNumericsKind.Vector4);
	public Quaternion Quaternion(ulong handle) => Get<Quaternion>(handle, LumineNumericsKind.Quaternion);

	public bool Release(ulong handle) => _entries.TryRemove(handle, out _);

	private ulong Add(LumineNumericsKind kind, object value) {
		ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
		var handle = checked((ulong)Interlocked.Increment(ref _nextHandle));
		if (!_entries.TryAdd(handle, new Entry(kind,
			value))) throw new InvalidOperationException("Numerics handle collision.");
		return handle;
	}

	private T Get<T>(ulong handle, LumineNumericsKind kind) where T : struct {
		if (handle == 0 || !_entries.TryGetValue(handle,
			out var entry)) throw new LumineTrap($"Invalid numerics handle {handle}.");
		if (entry.Kind != kind || entry.Value is not T value) throw new LumineTrap($"Numerics handle {handle} is {entry.Kind}, expected {kind}.");
		return value;
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		_entries.Clear();
	}
}
