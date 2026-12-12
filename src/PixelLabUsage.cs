using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;

using static WfSysMon.L;

namespace WfSysMon;

record PixelLabSnapshot(
    string? Plan,          // subscription.plan (opcional): nome do plano
    string? Status,        // subscription.status: active, trial, expired ou none
    double Generations,    // geracoes restantes do plano
    double Total,          // geracoes do plano no periodo
    double Usd,            // creditos avulsos, em US$
    DateTime FetchedAt);

record PixelLabState(
    PixelLabSnapshot? Snapshot,
    string? Error,
    bool Loading,
    bool NeedsLogin,
    DateTime? NextRefresh,
    int Version);

// Saldo da conta do PixelLab pela API oficial (GET /v2/balance, com o token da API).
// O saldo so muda quando o usuario gera algo, entao a consulta e espacada; R atualiza na hora.
sealed class PixelLabUsage : IDisposable
{
    public const string AccountUrl = "https://www.pixellab.ai/account";
    const string BalanceUrl = "https://api.pixellab.ai/v2/balance";

    public static string NotConnectedMessage => T("conta do PixelLab não conectada", "PixelLab account not connected");

    static readonly TimeSpan RefreshInterval = TimeSpan.FromMinutes(2);
    static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(1);

    readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
    readonly CancellationTokenSource _cts = new();
    readonly SemaphoreSlim _wake = new(0, 1);
    volatile PixelLabState _state = new(null, null, true, false, null, 0);

    public PixelLabState State => _state;

    public void Start() => _ = Task.Run(LoopAsync);

    public void RefreshNow()
    {
        try { _wake.Release(); }
        catch (SemaphoreFullException) { /* ja ha uma consulta pendente: nao acumula */ }
    }

    // Depois de entrar ou sair: esquece o saldo anterior e consulta na hora.
    public void Reset()
    {
        Update(s => s with { Snapshot = null, Error = null, NeedsLogin = false, Loading = true });
        RefreshNow();
    }

    async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            Update(s => s with { Loading = true });

            TimeSpan wait;
            var token = PixelLabCredential.Read();
            if (token is null)
            {
                wait = Timeout.InfiniteTimeSpan;  // aguarda o login (Reset)
                Update(s => s with { Snapshot = null, Error = NotConnectedMessage, Loading = false, NeedsLogin = true, NextRefresh = null });
            }
            else
            {
                try
                {
                    var snap = await FetchAsync(_http, token, _cts.Token);
                    wait = RefreshInterval;
                    Update(s => s with { Snapshot = snap, Error = null, Loading = false, NeedsLogin = false, NextRefresh = DateTime.Now + wait });
                }
                catch (OperationCanceledException) when (_cts.IsCancellationRequested)
                {
                    return;
                }
                catch (InvalidTokenException ex)
                {
                    wait = Timeout.InfiniteTimeSpan;
                    Update(s => s with { Snapshot = null, Error = ex.Message, Loading = false, NeedsLogin = true, NextRefresh = null });
                }
                catch (Exception ex)
                {
                    wait = RetryInterval;
                    Update(s => s with { Error = ex.Message, Loading = false, NextRefresh = DateTime.Now + wait });
                }
            }

            try { await _wake.WaitAsync(wait, _cts.Token); }
            catch (OperationCanceledException) { return; }
        }
    }

    void Update(Func<PixelLabState, PixelLabState> change)
    {
        lock (_cts)
        {
            var s = change(_state);
            _state = s with { Version = _state.Version + 1 };
        }
    }

    // Confere um token antes de guarda-lo. Devolve null se ele vale, ou o motivo da recusa.
    public static async Task<string?> ValidateAsync(string token, CancellationToken ct = default)
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        try
        {
            await FetchAsync(http, token, ct);
            return null;
        }
        catch (Exception ex) when (ex is InvalidTokenException or InvalidOperationException or HttpRequestException or JsonException)
        {
            return ex.Message;
        }
        catch (TaskCanceledException)
        {
            return T("o PixelLab não respondeu", "PixelLab did not respond");
        }
    }

    static async Task<PixelLabSnapshot> FetchAsync(HttpClient http, string token, CancellationToken ct)
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, BalanceUrl);
        req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        req.Headers.UserAgent.ParseAdd("wf-sys-mon");

        using var resp = await http.SendAsync(req, ct);
        if (resp.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
            throw new InvalidTokenException(T($"token do PixelLab recusado (HTTP {(int)resp.StatusCode})", $"PixelLab token rejected (HTTP {(int)resp.StatusCode})"));
        if (!resp.IsSuccessStatusCode)
            throw new InvalidOperationException(T($"HTTP {(int)resp.StatusCode} ao consultar o PixelLab", $"HTTP {(int)resp.StatusCode} while querying PixelLab"));

        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStreamAsync(ct));
        return Parse(doc.RootElement);
    }

    // Campos opcionais podem faltar: sem assinatura, so os creditos; sem creditos, so a assinatura.
    internal static PixelLabSnapshot Parse(JsonElement root)
    {
        var credits = JsonRead.Obj(root, "credits");
        var sub = JsonRead.Obj(root, "subscription");
        if (credits is null && sub is null)
            throw new InvalidOperationException(T("resposta do PixelLab sem saldo", "PixelLab response has no balance"));

        var usd = credits is { } c ? JsonRead.Num(c, "usd") ?? 0 : 0;
        var status = sub is { } s1 ? JsonRead.Str(s1, "status") : null;
        var plan = sub is { } s2 ? JsonRead.Str(s2, "plan") : null;
        var generations = sub is { } s3 ? JsonRead.Num(s3, "generations") ?? 0 : 0;
        var total = sub is { } s4 ? JsonRead.Num(s4, "total") ?? 0 : 0;

        return new PixelLabSnapshot(plan, status, Math.Max(0, generations), Math.Max(0, total), usd, DateTime.Now);
    }

    // O que o usuario colou: tira espacos, quebras de linha, aspas e um "Bearer " copiado junto.
    public static string CleanToken(string text)
    {
        var t = text.Trim().Trim('"', '\'').Trim();
        if (t.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) t = t[7..].Trim();
        return new string(t.Where(ch => !char.IsWhiteSpace(ch) && !char.IsControl(ch)).ToArray());
    }

    public void Dispose()
    {
        _cts.Cancel();
        _http.Dispose();
    }

    sealed class InvalidTokenException(string message) : Exception(message);
}
