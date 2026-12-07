using System.Collections.Concurrent;
using System.Net.Sockets;

namespace Lumine;

/// <summary>Per-VM TCP/UDP handle store used by System.Net.Sockets metadata/runtime intrinsics.</summary>
public sealed class LumineNetworkService : IDisposable {
	private const int DefaultIoTimeoutMilliseconds = 10_000;
	private readonly ConcurrentDictionary<ulong, TcpClient> _tcp = new();
	private readonly ConcurrentDictionary<ulong, UdpClient> _udp = new();
	private long _nextHandle;
	private int _disposed;

	public ulong CreateTcp() {
		ThrowIfDisposed();
		var handle = NextHandle();
		var client = new TcpClient {
			NoDelay = true,
			ReceiveTimeout = DefaultIoTimeoutMilliseconds,
			SendTimeout = DefaultIoTimeoutMilliseconds
		};
		if (!_tcp.TryAdd(handle, client)) {
			client.Dispose();
			throw new InvalidOperationException("TCP handle collision.");
		}
		return handle;
	}

	public bool TcpConnect(ulong handle, string host, int port) {
		ValidateEndpoint(host, port);
		var client = Tcp(handle);
		try {
			using var timeout = new CancellationTokenSource(DefaultIoTimeoutMilliseconds);
			client.ConnectAsync(host, port, timeout.Token).GetAwaiter().GetResult();
			return client.Connected;
		} catch (OperationCanceledException) {
			return false;
		} catch (SocketException) {
			return false;
		}
	}

	public bool TcpConnected(ulong handle) => Tcp(handle).Connected;
	public int TcpAvailable(ulong handle) => Tcp(handle).Available;

	public int TcpSend(ulong handle, ReadOnlySpan<byte> data) {
		var client = Tcp(handle);
		if (!client.Connected) throw new LumineTrap("TcpClient is not connected.");
		try {
			client.GetStream().Write(data);
			return data.Length;
		} catch (IOException ex) {
			throw new LumineTrap($"TCP send failed: {ex.Message}");
		}
	}

	public int TcpReceive(ulong handle, Span<byte> destination) {
		var client = Tcp(handle);
		if (!client.Connected) throw new LumineTrap("TcpClient is not connected.");
		try {
			return client.GetStream().Read(destination);
		} catch (IOException ex) {
			throw new LumineTrap($"TCP receive failed: {ex.Message}");
		}
	}

	public bool ReleaseTcp(ulong handle) {
		if (!_tcp.TryRemove(handle, out var client)) return false;
		client.Dispose();
		return true;
	}

	public ulong CreateUdp() {
		ThrowIfDisposed();
		var handle = NextHandle();
		var client = new UdpClient();
		client.Client.ReceiveTimeout = DefaultIoTimeoutMilliseconds;
		client.Client.SendTimeout = DefaultIoTimeoutMilliseconds;
		if (!_udp.TryAdd(handle, client)) {
			client.Dispose();
			throw new InvalidOperationException("UDP handle collision.");
		}
		return handle;
	}

	public bool UdpConnect(ulong handle, string host, int port) {
		ValidateEndpoint(host, port);
		try {
			Udp(handle).Connect(host, port);
			return true;
		} catch (SocketException) {
			return false;
		}
	}

	public int UdpAvailable(ulong handle) => Udp(handle).Available;

	public int UdpSend(ulong handle, ReadOnlySpan<byte> data) {
		var bytes = data.ToArray();
		try {
			return Udp(handle).Send(bytes, bytes.Length);
		} catch (InvalidOperationException ex) {
			throw new LumineTrap($"UDP client is not connected: {ex.Message}");
		} catch (SocketException ex) {
			throw new LumineTrap($"UDP send failed: {ex.Message}");
		}
	}

	public int UdpSendTo(ulong handle, ReadOnlySpan<byte> data, string host, int port) {
		ValidateEndpoint(host, port);
		var bytes = data.ToArray();
		try {
			return Udp(handle).Send(bytes, bytes.Length, host, port);
		} catch (SocketException ex) {
			throw new LumineTrap($"UDP send failed: {ex.Message}");
		}
	}

	public int UdpReceive(ulong handle, Span<byte> destination) {
		System.Net.IPEndPoint remote = new(System.Net.IPAddress.Any, 0);
		byte[] data;
		try {
			data = Udp(handle).Receive(ref remote);
		} catch (SocketException ex) {
			throw new LumineTrap($"UDP receive failed: {ex.Message}");
		}
		var count = Math.Min(destination.Length, data.Length);
		data.AsSpan(0, count).CopyTo(destination);
		return count;
	}

	public bool ReleaseUdp(ulong handle) {
		if (!_udp.TryRemove(handle, out var client)) return false;
		client.Dispose();
		return true;
	}

	private TcpClient Tcp(ulong handle) => handle != 0 && _tcp.TryGetValue(handle, out var client)
		? client
		: throw new LumineTrap($"Invalid TcpClient handle {handle}.");

	private UdpClient Udp(ulong handle) => handle != 0 && _udp.TryGetValue(handle, out var client)
		? client
		: throw new LumineTrap($"Invalid UdpClient handle {handle}.");

	private ulong NextHandle() => checked((ulong)Interlocked.Increment(ref _nextHandle));
	private void ThrowIfDisposed() => ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

	private static void ValidateEndpoint(string host, int port) {
		if (string.IsNullOrWhiteSpace(host)) throw new LumineTrap("Network host cannot be empty.");
		if (port is < 1 or > 65535) throw new LumineTrap($"Port {port} is outside 1..65535.");
	}

	public void Dispose() {
		if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
		foreach (var client in _tcp.Values) client.Dispose();
		foreach (var client in _udp.Values) client.Dispose();
		_tcp.Clear();
		_udp.Clear();
	}
}
