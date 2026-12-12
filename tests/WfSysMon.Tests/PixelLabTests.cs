using System.Text.Json;
using WfSysMon;
using Xunit;

// Saldo do PixelLab: leitura da resposta da API e o login com o token colado na propria TUI.
public class PixelLabTests
{
    static PixelLabSnapshot Parse(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return PixelLabUsage.Parse(doc.RootElement);
    }

    [Fact]
    public void ParsesBalance()
    {
        var snap = Parse("""{"credits":{"type":"usd","usd":12.5},"subscription":{"type":"generations","status":"trial","plan":"trial","generations":35,"total":40}}""");
        Assert.Equal("trial", snap.Plan);
        Assert.Equal("trial", snap.Status);
        Assert.Equal(35, snap.Generations);
        Assert.Equal(40, snap.Total);
        Assert.Equal(12.5, snap.Usd);
    }

    [Fact]
    public void ParsesPartialBalance()
    {
        var creditsOnly = Parse("""{"credits":{"type":"usd","usd":3}}""");
        Assert.Equal(0, creditsOnly.Total);
        Assert.Equal(3, creditsOnly.Usd);

        var noPlanName = Parse("""{"subscription":{"status":"active","generations":-2,"total":2000}}""");
        Assert.Null(noPlanName.Plan);
        Assert.Equal(0, noPlanName.Generations);  // saldo negativo nao vira consumo acima de 100%

        Assert.Throws<InvalidOperationException>(() => Parse("""{"other":1}"""));
    }

    [Theory]
    [InlineData("HARDWARE", "HARDWARE")]
    [InlineData("ARTIFICIAL INTELLIGENCE", "ARTIFICIAL…")]
    [InlineData("INTELIGÊNCIA ARTIFICIAL", "INTELIGÊNCIA…")]
    [InlineData("SUPERCALIFRAGILISTIC", "SUPERCALIFRA…")]
    public void StripNameKeepsTheSameLength(string name, string expected) =>
        Assert.Equal(expected, TuiApp.StripName(name));

    [Theory]
    [InlineData("  abc-123  ", "abc-123")]
    [InlineData("\"abc-123\"\r\n", "abc-123")]
    [InlineData("Bearer abc-123", "abc-123")]
    [InlineData("abc\n-123", "abc-123")]
    public void CleansPastedToken(string pasted, string expected) =>
        Assert.Equal(expected, PixelLabUsage.CleanToken(pasted));
}

public partial class UiTests
{
    static PixelLabState PixelLabConnected() =>
        new(new PixelLabSnapshot("trial", "trial", 35, 40, 0, DateTime.Now), null, false, false, null, 1);

    static PixelLabState PixelLabSignedOut() =>
        new(null, PixelLabUsage.NotConnectedMessage, false, true, null, 1);

    static (TuiApp App, List<string> Log, List<(string Token, Action<string?> Done)> Saves) NewPixelLabApp()
    {
        var log = new List<string>();
        var saves = new List<(string, Action<string?>)>();
        var app = new TuiApp(new UiActions(() => log.Add("refresh"), () => log.Add("github"), () => HasGh, () => log.Add("claude"),
            done => done(null), done => done(null), () => log.Add("check"), done => done(null), done => done(null), done => done(null),
            () => log.Add("check-update"), _ => { }, () => log.Add("quit"),
            OpenPixelLabAccount: () => log.Add("pixellab-open"),
            SavePixelLabToken: (token, done) => saves.Add((token, done)),
            LogoutPixelLab: done => { log.Add("pixellab-logout"); done(null); }));
        return (app, log, saves);
    }

    static void WithPortuguese(Action test)
    {
        var language = Settings.Current.Language;
        var show = Settings.Current.ShowPixelLab;
        Settings.Current.Language = "pt";
        Settings.Current.ShowPixelLab = true;
        try { test(); }
        finally
        {
            Settings.Current.Language = language;
            Settings.Current.ShowPixelLab = show;
        }
    }

    // Abre a aba Contas e seleciona a linha do PixelLab (a terceira, depois de Copilot e Claude).
    static void SelectPixelLab(TuiApp app, UiData data)
    {
        app.Build(data, 100, 60);
        app.Handle(new KeyInput(ConsoleKey.A, 'a'));
        app.Build(data, 100, 60);
        app.Handle(new KeyInput(ConsoleKey.DownArrow, '\0'));
        app.Handle(new KeyInput(ConsoleKey.DownArrow, '\0'));
    }

    static void Type(TuiApp app, string text)
    {
        foreach (var ch in text) app.Handle(new KeyInput(ConsoleKey.NoName, ch));
    }

    [Fact]
    public void PixelLabLoginTakesPastedTokenWithoutShowingIt() => WithPortuguese(() =>
    {
        var data = Data() with { PixelLab = PixelLabSignedOut() };
        var (app, log, saves) = NewPixelLabApp();
        SelectPixelLab(app, data);

        var before = Dump(app.Build(data, 100, 60));
        Assert.Contains("PixelLab", before);
        Assert.Contains("Contas (1)", before);  // conta pendente, como as outras

        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Contains("pixellab-open", log);
        var steps = Dump(app.Build(data, 100, 60));
        Assert.Contains("pixellab.ai/account", steps);
        Assert.Contains("cole o token aqui", steps);

        // Letras vao para o campo: "q" nao fecha o app, "s" nao troca de aba.
        Type(app, "qs-secret-xyz");
        app.Handle(new KeyInput(ConsoleKey.Backspace, '\b'));
        var typed = Dump(app.Build(data, 100, 60));
        Assert.DoesNotContain("quit", log);
        Assert.DoesNotContain("secret", typed);
        Assert.Contains("12 caracteres", typed);

        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Single(saves);
        Assert.Equal("qs-secret-xy", saves[0].Token);
        Assert.Contains("Validando", Dump(app.Build(data, 100, 60)));

        saves[0].Done(null);
        var after = Dump(app.Build(data with { PixelLab = PixelLabConnected() }, 100, 60));
        Assert.Contains("Conectado ao PixelLab", after);
        Assert.DoesNotContain("cole o token", after);
        Assert.Contains("Trial", after);
    });

    [Fact]
    public void PixelLabRejectedTokenKeepsTheFieldOpen() => WithPortuguese(() =>
    {
        var data = Data() with { PixelLab = PixelLabSignedOut() };
        var (app, _, saves) = NewPixelLabApp();
        SelectPixelLab(app, data);
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));

        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));  // vazio: nem chega a enviar
        Assert.Empty(saves);
        Assert.Contains("cole o token antes de confirmar", Dump(app.Build(data, 100, 60)));

        Type(app, "wrong");
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        saves[0].Done("token do PixelLab recusado (HTTP 401)");
        var screen = Dump(app.Build(data, 100, 60));
        Assert.Contains("HTTP 401", screen);
        Assert.Contains("cole o token aqui", screen);  // o campo volta vazio para tentar de novo

        app.Handle(new KeyInput(ConsoleKey.Escape, '\u001b'));
        var cancelled = Dump(app.Build(data, 100, 60));
        Assert.DoesNotContain("cole o token", cancelled);
        Assert.Contains("Não conectado", cancelled);
    });

    [Fact]
    public void PixelLabSignOutAsksFirst() => WithPortuguese(() =>
    {
        var data = Data() with { PixelLab = PixelLabConnected() };
        var (app, log, _) = NewPixelLabApp();
        SelectPixelLab(app, data);
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Contains("Gerenciador de Credenciais", Dump(app.Build(data, 100, 60)));
        Assert.DoesNotContain("pixellab-logout", log);

        app.Handle(new KeyInput(ConsoleKey.S, 's'));
        Assert.Contains("pixellab-logout", log);
    });

    [Fact]
    public void PixelLabPanelShowsGenerations() => WithPortuguese(() =>
    {
        var rendered = string.Join("\n", Screen.RenderLines(Dashboard.PixelLabPanel(PixelLabConnected(), 90), 90));
        var screen = System.Text.RegularExpressions.Regex.Replace(rendered, "\u001b\\[[0-9;]*[A-Za-z]", "");
        Assert.Contains("PixelLab", screen);
        Assert.Contains("35 restantes", screen);
        Assert.Contains("5 / 40 usadas", screen);
        Assert.Contains("US$ 0.00", screen);
    });
}
