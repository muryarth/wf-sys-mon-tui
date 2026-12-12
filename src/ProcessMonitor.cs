using System.Runtime.InteropServices;

namespace WfSysMon;

// Um processo na lista. Cpu e Gpu em % da maquina inteira; Memory em bytes (working set privado, o mesmo
// numero da coluna "Memoria" do Gerenciador de Tarefas). Gpu e null quando os contadores nao responderam.
sealed record ProcessInfo(int Pid, string Name, double Cpu, long Memory, double? Gpu);

sealed record ProcessSnapshot(IReadOnlyList<ProcessInfo> Items, long TotalMemory, bool GpuAvailable, DateTime TakenAt, int Version);

// Lista de processos para a aba Processos, lida so enquanto a aba esta aberta (Active).
// CPU e memoria: NtQuerySystemInformation(SystemProcessInformation), a mesma fonte do Gerenciador de
// Tarefas; le todos os processos, inclusive os protegidos, sem abrir nenhum deles e sem administrador.
// GPU: contadores "GPU Engine" (PDH). Por processo vale o motor mais ocupado, como no Gerenciador.
sealed class ProcessMonitor : IDisposable
{
    static readonly TimeSpan Interval = TimeSpan.FromSeconds(2);

    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _wake = new(0, 1);
    readonly GpuEngineCounters _gpu = new();
    Dictionary<int, (long Cpu, long Create)> _last = [];
    long _lastAt;
    volatile ProcessSnapshot? _snapshot;
    volatile bool _active;
    int _version;

    public ProcessSnapshot? Snapshot => _snapshot;

    // Ligada pela aba: fora dela nada e lido.
    public bool Active
    {
        get => _active;
        set
        {
            if (_active == value) return;
            _active = value;
            if (value) RefreshNow();
        }
    }

    public void Start() => _ = Task.Run(LoopAsync);

    public void RefreshNow()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* ja ha uma leitura pendente */ }
    }

    async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            if (_active)
            {
                try { Sample(); }
                catch (Exception) { /* leitura falhou: tenta de novo no proximo ciclo */ }
            }

            try { await _wake.WaitAsync(_active ? Interval : Timeout.InfiniteTimeSpan, _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    void Sample()
    {
        var now = DateTime.UtcNow.Ticks;
        // Intervalo curto demais (um R logo depois da leitura) distorce a CPU: o tempo do processador anda em
        // degraus de ~15,6 ms. Fica com a leitura atual.
        if (_snapshot is not null && now - _lastAt < TimeSpan.TicksPerSecond) return;
        var raw = ReadProcesses();
        var gpu = _gpu.Read();

        // CPU: tempo de processador gasto desde a leitura anterior / tempo de relogio / nucleos.
        // A primeira leitura (ou um PID reaproveitado por outro processo) ainda nao tem base: 0%.
        var wall = (double)(now - _lastAt) * Environment.ProcessorCount;
        var current = new Dictionary<int, (long, long)>(raw.Count);
        var items = new List<ProcessInfo>(raw.Count);
        foreach (var p in raw)
        {
            current[p.Pid] = (p.CpuTime, p.CreateTime);
            var cpu = _lastAt > 0 && wall > 0 && _last.TryGetValue(p.Pid, out var before) && before.Create == p.CreateTime
                ? Math.Clamp((p.CpuTime - before.Cpu) / wall * 100, 0, 100)
                : 0;
            double? g = gpu is null ? null : gpu.TryGetValue(p.Pid, out var v) ? v : 0;
            items.Add(new ProcessInfo(p.Pid, p.Name, cpu, p.PrivateWorkingSet, g));
        }
        _last = current;
        _lastAt = now;

        _snapshot = new ProcessSnapshot(items, TotalMemory(), gpu is not null, DateTime.Now, Interlocked.Increment(ref _version));
    }

    static long TotalMemory()
    {
        var info = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref info) ? (long)info.TotalPhys : 0;
    }

    record struct RawProcess(int Pid, string Name, long CpuTime, long CreateTime, long PrivateWorkingSet);

    // Percorre a lista SYSTEM_PROCESS_INFORMATION (layout x64). O PID 0 (ocioso) fica de fora.
    static List<RawProcess> ReadProcesses()
    {
        var size = 1 << 20;
        while (true)
        {
            var buffer = Marshal.AllocHGlobal(size);
            try
            {
                var status = NtQuerySystemInformation(SystemProcessInformation, buffer, size, out var needed);
                if (status == StatusInfoLengthMismatch)
                {
                    size = Math.Max(needed, size) + (1 << 16);  // a lista pode crescer entre as chamadas
                    continue;
                }
                if (status != 0) throw new InvalidOperationException($"NtQuerySystemInformation: 0x{status:X8}");

                var list = new List<RawProcess>(512);
                var offset = 0;
                while (true)
                {
                    var entry = buffer + offset;
                    var pid = (int)Marshal.ReadInt64(entry, 0x50);
                    if (pid != 0)
                    {
                        var nameLength = (ushort)Marshal.ReadInt16(entry, 0x38);
                        var namePtr = Marshal.ReadIntPtr(entry, 0x40);
                        var name = namePtr == 0 ? "?" : Marshal.PtrToStringUni(namePtr, nameLength / 2);
                        list.Add(new RawProcess(pid, name,
                            CpuTime: Marshal.ReadInt64(entry, 0x28) + Marshal.ReadInt64(entry, 0x30),   // user + kernel (100 ns)
                            CreateTime: Marshal.ReadInt64(entry, 0x20),
                            PrivateWorkingSet: Marshal.ReadInt64(entry, 0x08)));
                    }
                    var next = Marshal.ReadInt32(entry, 0);
                    if (next == 0) break;
                    offset += next;
                }
                return list;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _gpu.Dispose();
    }

    const int SystemProcessInformation = 5;
    const uint StatusInfoLengthMismatch = 0xC0000004;

    [DllImport("ntdll.dll")]
    static extern uint NtQuerySystemInformation(int infoClass, nint info, int length, out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

// Uso de GPU por processo pelos contadores de desempenho "GPU Engine" (PDH), os mesmos do Gerenciador de
// Tarefas. Cada instancia e um motor de um processo: "pid_1234_luid_0x..._phys_0_eng_3_engtype_3D".
sealed class GpuEngineCounters : IDisposable
{
    nint _query;
    nint _counter;
    bool _failed;
    bool _primed;

    // Por PID, em %; null se os contadores nao estao disponiveis. A primeira leitura so prepara a base.
    public Dictionary<int, double>? Read()
    {
        if (_failed) return null;
        if (_query == 0)
        {
            if (PdhOpenQueryW(null, 0, out _query) != 0
                || PdhAddEnglishCounterW(_query, @"\GPU Engine(*)\Utilization Percentage", 0, out _counter) != 0)
            {
                _failed = true;
                return null;
            }
        }

        if (PdhCollectQueryData(_query) != 0) return _primed ? [] : null;
        if (!_primed)
        {
            _primed = true;
            return [];
        }

        var size = 0;
        var count = 0;
        var status = PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref size, ref count, 0);
        if (status != PdhMoreData) return [];

        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (PdhGetFormattedCounterArrayW(_counter, PdhFmtDouble, ref size, ref count, buffer) != 0) return [];
            var engines = new List<(string Name, double Value)>(count);
            for (var i = 0; i < count; i++)
            {
                var item = buffer + i * ItemSize;
                var name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(item, 0)) ?? "";
                var cstatus = (uint)Marshal.ReadInt32(item, 8);
                if (cstatus is 0 or 1)  // PDH_CSTATUS_VALID_DATA / NEW_DATA
                    engines.Add((name, BitConverter.Int64BitsToDouble(Marshal.ReadInt64(item, 16))));
            }
            return Aggregate(engines);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    // Soma os motores do mesmo tipo (3D, Copy, VideoDecode...) de cada processo e fica com o tipo mais
    // ocupado, como a coluna GPU do Gerenciador de Tarefas.
    internal static Dictionary<int, double> Aggregate(IEnumerable<(string Name, double Value)> engines)
    {
        var byType = new Dictionary<(int Pid, string Type), double>();
        foreach (var (name, value) in engines)
        {
            if (ParseInstance(name) is not { } key || value <= 0) continue;
            byType[key] = byType.GetValueOrDefault(key) + value;
        }

        var result = new Dictionary<int, double>();
        foreach (var ((pid, _), value) in byType)
            result[pid] = Math.Min(100, Math.Max(result.GetValueOrDefault(pid), value));
        return result;
    }

    internal static (int Pid, string Type)? ParseInstance(string name)
    {
        if (!name.StartsWith("pid_", StringComparison.Ordinal)) return null;
        var end = name.IndexOf('_', 4);
        if (end < 0 || !int.TryParse(name.AsSpan(4, end - 4), out var pid)) return null;
        var t = name.LastIndexOf("engtype_", StringComparison.Ordinal);
        return (pid, t < 0 ? "" : name[(t + 8)..]);
    }

    public void Dispose()
    {
        if (_query != 0) PdhCloseQuery(_query);
        _query = 0;
    }

    const uint PdhFmtDouble = 0x00000200;
    const uint PdhMoreData = 0x800007D2;
    const int ItemSize = 24;  // PDH_FMT_COUNTERVALUE_ITEM_W no x64: nome (8) + status (4) + folga (4) + valor (8)

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhOpenQueryW(string? dataSource, nint userData, out nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhAddEnglishCounterW(nint query, string path, nint userData, out nint counter);

    [DllImport("pdh.dll")]
    static extern uint PdhCollectQueryData(nint query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhGetFormattedCounterArrayW(nint counter, uint format, ref int bufferSize, ref int itemCount, nint items);

    [DllImport("pdh.dll")]
    static extern uint PdhCloseQuery(nint query);
}
