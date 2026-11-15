using System.Threading.Channels;
using Homebase.Core;
using Homebase.Host.Mcp;
using Homebase.Host.Terminal;

namespace Homebase.Host.Assistant;

/// <summary>
/// The one Claude Code session per host: launched in a ConPTY in the data folder, against the calendar
/// MCP server, shared by every open browser tab. Keeps a replay buffer so a tab that (re)connects sees
/// the current screen. Adapted from BackSeat's ClaudeSessionLauncher and TerminalStream.
/// </summary>
public sealed class AssistantSession : IDisposable
{
    private const int ReplayCapacity = 256 * 1024;
    private const string Paste = "\x1b[200~", PasteEnd = "\x1b[201~";

    private readonly CalendarStore _store;
    private readonly McpServer _mcp;
    private readonly object _gate = new();
    private readonly byte[] _ring = new byte[ReplayCapacity];
    private int _start, _length;
    private readonly List<Channel<byte[]>> _clients = [];
    private ConPtyProcess? _pty;
    private short _cols = 120, _rows = 30;

    public bool IsActive { get; private set; }
    public string? LastError { get; private set; }
    public event Action? StateChanged;

    public AssistantSession(CalendarStore store, McpServer mcp)
    {
        _store = store;
        _mcp = mcp;
    }

    public string DataDirectory => _store.DataDirectory;

    // ------------------------------------------------------------------ lifecycle

    public void Start()
    {
        lock (_gate)
        {
            if (IsActive) return;
            PrepareFolder();
            _pty?.Dispose();
            var pty = new ConPtyProcess();
            pty.OutputReceived += OnOutput;
            pty.Exited += (_, _) =>
            {
                lock (_gate)
                {
                    if (!ReferenceEquals(_pty, pty)) return;
                    IsActive = false;
                }
                StateChanged?.Invoke();
            };
            var model = _store.Settings.AssistantModel;
            var args = $"--mcp-config \"{Path.Combine(DataDirectory, "mcp.json")}\" --strict-mcp-config" +
                       (string.IsNullOrWhiteSpace(model) ? "" : $" --model {model.Trim()}");
            try
            {
                pty.Start($"claude {args}", DataDirectory, _cols, _rows);
            }
            catch (Exception ex)
            {
                LastError = $"Couldn't start Claude Code ({ex.Message}). Is the 'claude' CLI installed and on PATH?";
                pty.Dispose();
                StateChanged?.Invoke();
                return;
            }
            _pty = pty;
            LastError = null;
            IsActive = true;
        }
        StateChanged?.Invoke();
    }

    public void Stop()
    {
        lock (_gate)
        {
            _pty?.Dispose();
            _pty = null;
            IsActive = false;
        }
        StateChanged?.Invoke();
    }

    public void Restart()
    {
        Stop();
        lock (_gate)
        {
            _start = _length = 0;
        }
        OnOutput("\x1b[2J\x1b[H"u8.ToArray());
        Start();
    }

    /// <summary>Writes the session's working folder: role (CLAUDE.md), permissions, and the MCP config.</summary>
    private void PrepareFolder()
    {
        Directory.CreateDirectory(DataDirectory);
        Directory.CreateDirectory(Path.Combine(DataDirectory, "imports"));
        File.WriteAllText(Path.Combine(DataDirectory, "mcp.json"), _mcp.BuildClientConfig("homebase"));
        File.WriteAllText(Path.Combine(DataDirectory, "CLAUDE.md"), ClaudeInstructions.Text);
        var settingsDir = Path.Combine(DataDirectory, ".claude");
        Directory.CreateDirectory(settingsDir);
        var settingsPath = Path.Combine(settingsDir, "settings.json");
        if (!File.Exists(settingsPath)) File.WriteAllText(settingsPath, ClaudeInstructions.Permissions);
    }

    // ------------------------------------------------------------------ input

    public void WriteInput(string text) => _pty?.WriteInput(text);

    public void Resize(short cols, short rows)
    {
        _cols = cols;
        _rows = rows;
        _pty?.Resize(cols, rows);
    }

    /// <summary>Sends a prompt as if typed: bracketed paste, then Enter.</summary>
    public bool SendPrompt(string text)
    {
        if (!IsActive || _pty is null) return false;
        var clean = text.Replace("\x1b", "").Replace("\r\n", "\n").Trim();
        if (clean.Length == 0) return false;
        _pty.WriteInput(Paste + clean + PasteEnd);
        var pty = _pty;
        _ = Task.Delay(120).ContinueWith(_ => pty.WriteInput("\r"));
        return true;
    }

    // ------------------------------------------------------------------ output fan-out

    private void OnOutput(byte[] bytes)
    {
        lock (_gate)
        {
            Append(bytes);
            foreach (var c in _clients) c.Writer.TryWrite(bytes);
        }
    }

    private void Append(ReadOnlySpan<byte> bytes)
    {
        var src = bytes[Math.Max(0, bytes.Length - ReplayCapacity)..];
        var write = (_start + _length) % ReplayCapacity;
        var first = Math.Min(src.Length, ReplayCapacity - write);
        src[..first].CopyTo(_ring.AsSpan(write));
        src[first..].CopyTo(_ring);
        _length += src.Length;
        if (_length > ReplayCapacity)
        {
            _start = (_start + _length - ReplayCapacity) % ReplayCapacity;
            _length = ReplayCapacity;
        }
    }

    public Subscription Subscribe()
    {
        var channel = Channel.CreateUnbounded<byte[]>(new UnboundedChannelOptions { SingleReader = true });
        byte[] replay;
        lock (_gate)
        {
            replay = new byte[_length];
            var first = Math.Min(_length, ReplayCapacity - _start);
            _ring.AsSpan(_start, first).CopyTo(replay);
            _ring.AsSpan(0, _length - first).CopyTo(replay.AsSpan(first));
            _clients.Add(channel);
        }
        var skip = 0;
        while (skip < replay.Length && (replay[skip] & 0xC0) == 0x80) skip++;
        if (skip > 0) replay = replay[skip..];
        return new Subscription(this, channel, replay);
    }

    private void Unsubscribe(Channel<byte[]> channel)
    {
        lock (_gate) _clients.Remove(channel);
        channel.Writer.TryComplete();
    }

    public sealed class Subscription(AssistantSession owner, Channel<byte[]> channel, byte[] replay) : IDisposable
    {
        public byte[] Replay { get; } = replay;
        public ChannelReader<byte[]> Output => channel.Reader;
        public void Dispose() => owner.Unsubscribe(channel);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _pty?.Dispose();
            _pty = null;
            foreach (var c in _clients) c.Writer.TryComplete();
            _clients.Clear();
        }
    }
}
