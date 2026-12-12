using System.Text.RegularExpressions;
using WfSysMon;
using Xunit;

public class ProcessTests
{
    static readonly ProcessInfo[] Sample =
    [
        new(4, "System", 0.4, 0, 0),
        new(1204, "dwm.exe", 1.2, 90L << 20, 3),
        new(3824, "chrome.exe", 12.5, 600L << 20, 45),
        new(16692, "Godot.exe", 62, 9L << 30, 80),
        new(27064, "chrome.exe", 0, 300L << 20, 0),
        new(5152, "MsMpEng.exe", 4, 380L << 20, null),
    ];

    [Fact]
    public void FiltersByNameOrPid()
    {
        Assert.Equal([3824, 27064], TuiApp.Arrange(Sample, "CHROME", ProcColumn.Pid, false).Select(p => p.Pid));
        Assert.Equal([16692], TuiApp.Arrange(Sample, "166", ProcColumn.Cpu, true).Select(p => p.Pid));
        Assert.Equal([1204], TuiApp.Arrange(Sample, " 12 ", ProcColumn.Cpu, true).Select(p => p.Pid));  // PID comeca com 12
        Assert.Empty(TuiApp.Arrange(Sample, "nada", ProcColumn.Cpu, true));
    }

    [Theory]
    [InlineData(ProcColumn.Cpu, true, 16692)]
    [InlineData(ProcColumn.Memory, true, 16692)]
    [InlineData(ProcColumn.Gpu, true, 16692)]
    [InlineData(ProcColumn.Gpu, false, 5152)]    // sem leitura de GPU fica no fim de quem e maior primeiro
    [InlineData(ProcColumn.Pid, false, 4)]
    [InlineData(ProcColumn.Name, false, 3824)]   // chrome antes de dwm; empate de nome pelo PID
    [InlineData(ProcColumn.Name, true, 4)]
    public void SortsByEveryColumn(ProcColumn column, bool desc, int first) =>
        Assert.Equal(first, TuiApp.Arrange(Sample, "", column, desc)[0].Pid);

    [Theory]
    [InlineData(ProcColumn.Cpu, 0, Severity.Idle)]
    [InlineData(ProcColumn.Cpu, 3, Severity.Low)]
    [InlineData(ProcColumn.Cpu, 12, Severity.Moderate)]
    [InlineData(ProcColumn.Cpu, 30, Severity.High)]
    [InlineData(ProcColumn.Cpu, 50, Severity.Critical)]
    [InlineData(ProcColumn.Memory, 26, Severity.Critical)]
    [InlineData(ProcColumn.Gpu, 45, Severity.High)]
    public void GradesSeverity(ProcColumn column, double value, Severity level) =>
        Assert.Equal(level, TuiApp.Grade(column, value));

    [Fact]
    public void ReadsGpuEngineInstances()
    {
        Assert.Equal((1234, "3D"), GpuEngineCounters.ParseInstance("pid_1234_luid_0x00000000_0x0000D1B5_phys_0_eng_0_engtype_3D"));
        Assert.Null(GpuEngineCounters.ParseInstance("_Total"));

        // Motores do mesmo tipo somam; entre tipos fica o maior, como no Gerenciador de Tarefas.
        var usage = GpuEngineCounters.Aggregate(
        [
            ("pid_10_luid_0x1_phys_0_eng_0_engtype_3D", 20),
            ("pid_10_luid_0x1_phys_0_eng_1_engtype_3D", 15),
            ("pid_10_luid_0x1_phys_0_eng_5_engtype_VideoDecode", 30),
            ("pid_11_luid_0x1_phys_0_eng_0_engtype_Copy", 0),
        ]);
        Assert.Equal(35, usage[10], 3);
        Assert.False(usage.ContainsKey(11));
    }

    [Theory]
    [InlineData("steamwebhelper.exe", "steamwebhelper.")]
    [InlineData("steamwebhelper.", "")]
    [InlineData("chrome  ", "")]
    [InlineData("svc host", "svc ")]
    [InlineData("", "")]
    public void CtrlBackspaceDeletesAWord(string before, string after) =>
        Assert.Equal(after, TuiApp.DeleteLastWord(before));

    [Fact]
    public void ProtectsEssentialProcesses()
    {
        Assert.False(TuiApp.CanKill(new ProcessInfo(4, "System", 0, 0, 0)));
        Assert.False(TuiApp.CanKill(new ProcessInfo(700, "csrss.exe", 0, 0, 0)));
        Assert.False(TuiApp.CanKill(new ProcessInfo(Environment.ProcessId, "testhost.exe", 0, 0, 0)));
        Assert.True(TuiApp.CanKill(new ProcessInfo(3824, "chrome.exe", 0, 0, 0)));
        Assert.True(ProcessKiller.SameName("chrome", "chrome.exe"));
        Assert.False(ProcessKiller.SameName("notepad", "chrome.exe"));
    }
}

public partial class UiTests
{
    static ProcessSnapshot Processes(params ProcessInfo[] items) =>
        new(items.Length > 0 ? items :
        [
            new(4, "System", 0.4, 0, 0),
            new(1204, "dwm.exe", 1.2, 90L << 20, 3),
            new(3824, "chrome.exe", 12.5, 600L << 20, 45),
            new(16692, "Godot.exe", 62, 9L << 30, 80),
            new(27064, "chrome.exe", 0, 300L << 20, 0),
        ], 32L << 30, true, new DateTime(2026, 12, 11, 23, 30, 0), 1);

    static (TuiApp App, List<string> Log, List<IReadOnlyList<ProcessInfo>> Kills) NewProcessApp()
    {
        var log = new List<string>();
        var kills = new List<IReadOnlyList<ProcessInfo>>();
        var app = new TuiApp(new UiActions(() => log.Add("refresh"), () => { }, () => HasGh, () => { },
            done => done(null), done => done(null), () => { }, done => done(null), done => done(null), done => done(null),
            () => { }, _ => { }, () => log.Add("quit"),
            WatchProcesses: on => log.Add(on ? "watch" : "unwatch"),
            KillProcesses: (targets, done) => { kills.Add(targets); done(null); }));
        return (app, log, kills);
    }

    static string Plain(string text) => Regex.Replace(text, @"\x1b\[[0-9;?]*[A-Za-z]", "");

    [Fact]
    public void ProcessTab() => WithPortuguese(() =>
    {
        var data = Data() with { Processes = Processes() };
        var (app, log, kills) = NewProcessApp();
        app.Build(data, 200, 50);

        app.Handle(new KeyInput(ConsoleKey.P, 'p'));
        Assert.Contains("watch", log);
        var screen = Plain(Dump(app.Build(data, 200, 50)));
        var lines = screen.Split('\n');
        var top = lines[0];
        Assert.True(top.IndexOf("Monitoramento") < top.IndexOf("Processos") && top.IndexOf("Processos") < top.IndexOf("Contas"), top);
        Assert.Contains("5 processos", screen);
        Assert.Contains("PID", screen);
        Assert.Contains(" CPU ▼ ", screen);         // ordenado por CPU, maior primeiro
        var header = screen.Split('\n').First(l => l.Contains("PID") && l.Contains("Nome"));
        Assert.True(header.IndexOf("Memória") < header.IndexOf("CPU") && header.IndexOf("CPU") < header.IndexOf("GPU"), header);
        Assert.DoesNotContain("23:30:00", screen);  // sem relogio repetido na aba
        Assert.Matches(@"9\.00 GB +28\.1%", screen);  // memoria em uso e % da RAM total, lado a lado
        Assert.DoesNotContain("━", screen);          // sem barras: so os numeros
        Assert.Contains("crítico", screen);         // legenda de gravidade

        var all = Array.FindIndex(lines, l => l.Contains("Todos os processos"));
        var rows = lines.Skip(all + 1).Where(l => Regex.IsMatch(l, @"\[[ ■-]\]")).ToList();
        Assert.Contains("Godot", rows[0]);
        Assert.DoesNotContain(".exe", screen);       // nomes sem a extensao
        Assert.Contains("▌", rows[0]);              // marcador de gravidade na borda
        Assert.DoesNotContain("▌", rows.First(r => r.Contains("dwm")));

        // Ordenar pela tecla (na ordem das colunas) e pelo clique no cabecalho; de novo inverte
        app.Handle(new KeyInput(ConsoleKey.D3, '3'));
        Assert.Contains("Memória ▼", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.D2, '2'));
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("Nome ▲", screen);
        Assert.Contains("chrome", screen.Split('\n').SkipWhile(l => !l.Contains("Todos os processos")).First(l => l.Contains("[ ]")));
        var frame = app.Build(data, 200, 50);
        var memHeader = frame.Regions.First(r => r.Hover == "sort:Memory");
        app.Handle(new MouseInput(memHeader.X + 1, memHeader.Y, true, 0));
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("Memória ▼", screen);
        app.Handle(new MouseInput(memHeader.X + 1, memHeader.Y, true, 0));
        Assert.Contains("Memória ▲", Plain(Dump(app.Build(data, 200, 50))));

        // Busca: "/" abre o campo; letras vao para ele (q nao fecha, s nao troca de aba)
        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "chrome");
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("2 de 5 processos", screen);
        Assert.DoesNotContain("Godot", screen);
        Assert.DoesNotContain("quit", log);
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        app.Handle(new KeyInput(ConsoleKey.Escape, '\u001b'));
        Assert.Contains("Godot", Plain(Dump(app.Build(data, 200, 50))));

        // Ctrl+Backspace apaga a ultima palavra; Ctrl+Delete limpa tudo; nenhum dos dois encerra processos
        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "steam web");
        app.Handle(new KeyInput(ConsoleKey.Backspace, '\u007f', Ctrl: true));
        Assert.Contains("steam ", Plain(Dump(app.Build(data, 200, 50))).Split('\n').First(l => l.Contains("Buscar")));
        Assert.DoesNotContain("web", Plain(Dump(app.Build(data, 200, 50))).Split('\n').First(l => l.Contains("Buscar")));
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        app.Handle(new KeyInput(ConsoleKey.Delete, '\0', Ctrl: true));   // campo fechado: ainda limpa, sem confirmar encerramento
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("5 processos", screen);
        Assert.DoesNotContain("Encerra", screen);

        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "166");
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("1 de 5 processos", screen);
        Assert.Contains("Godot", screen);
        app.Handle(new KeyInput(ConsoleKey.Escape, '\u001b'));

        // Navegar pelas abas continua com as setas
        app.Handle(new KeyInput(ConsoleKey.RightArrow, '\0'));
        Assert.Contains("unwatch", log);
        Assert.Contains("Claude Code", Dump(app.Build(data, 200, 50)));
    });

    [Fact]
    public void ProcessBatchKill() => WithPortuguese(() =>
    {
        var data = Data() with { Processes = Processes() };
        var (app, log, kills) = NewProcessApp();
        app.Build(data, 200, 50);
        app.Handle(new KeyInput(ConsoleKey.P, 'p'));
        app.Handle(new KeyInput(ConsoleKey.D2, '2'));   // por nome: System, chrome (grupo), dwm, Godot (A-Z)
        var frame = app.Build(data, 200, 50);
        var grupo = frame.Regions.First(r => r.Hover == "row:g:chrome.exe" && r.W > 10);
        app.Handle(new MouseInput(grupo.X + 40, grupo.Y, true, 0));   // abre o grupo: chrome 3824 e 27064 em linhas proprias
        frame = app.Build(data, 200, 50);

        // Hover: a linha sob o ponteiro ganha fundo e so ela redesenha
        var hoverRow = frame.Regions.First(r => r.Hover == "row:p:1204");
        app.Handle(new MouseInput(hoverRow.X + 30, hoverRow.Y, false, 0));
        Assert.Equal("row:p:1204", app.HoverKey);
        Assert.Contains("48;5;237m", app.Build(data, 200, 50).Rows[hoverRow.Y]);       // grey23
        Assert.DoesNotContain("48;5;237m", app.Build(data, 200, 50).Rows[hoverRow.Y + 1]);

        // Caixinhas: clique em qualquer ponto da linha marca (de novo, desmarca); Espaco em outra
        var box = frame.Regions.First(r => r.Hover == "row:p:3824");
        app.Handle(new MouseInput(box.X + 40, box.Y, true, 0));
        Assert.Contains("Encerrar 1", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new MouseInput(box.X + 40, box.Y, true, 0));
        Assert.DoesNotContain("Encerrar", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new MouseInput(box.X + 1, box.Y, true, 0));
        app.Handle(new KeyInput(ConsoleKey.DownArrow, '\0'));
        app.Handle(new KeyInput(ConsoleKey.Spacebar, ' '));
        var screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("Encerrar 2", screen);
        Assert.Equal(3, screen.Split('\n').Count(l => l.Contains("[■]")));   // os dois chrome e o grupo, cheio com todos marcados

        // Marcar tambem o System: fica de fora do lote, com aviso
        frame = app.Build(data, 200, 50);
        app.Handle(new MouseInput(frame.Regions.First(r => r.Hover == "row:p:4").X + 1, frame.Regions.First(r => r.Hover == "row:p:4").Y, true, 0));
        app.Handle(new KeyInput(ConsoleKey.Delete, '\0'));
        var confirm = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("Encerra 2 processos", confirm);
        Assert.Contains("Ficam de fora", confirm);
        Assert.Contains("System", confirm);
        Assert.Empty(kills);  // nada sem confirmar

        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Single(kills);
        Assert.Equal([3824, 27064], kills[0].Select(p => p.Pid).Order());
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("2 processos encerrados", screen);
        Assert.Contains("Buscar", screen);  // voltou para a aba

        // Caixinha do cabecalho: sem busca ela nem aparece (marcaria o PC inteiro); com busca, marca so o
        // que o filtro mostra; de novo, desmarca
        var after = Data() with { Processes = Processes(new ProcessInfo(1204, "dwm.exe", 1, 1, 0), new ProcessInfo(16692, "Godot.exe", 1, 1, 0), new ProcessInfo(5000, "Notepad.exe", 1, 1, 0)) };
        frame = app.Build(after, 200, 50);
        Assert.DoesNotContain("Encerrar", Plain(Dump(frame)));  // processos que terminaram sairam da selecao
        Assert.DoesNotContain(frame.Regions, r => r.Hover == "check:all");
        Assert.DoesNotContain("[ ]     PID", Plain(Dump(frame)));
        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "o");                                          // Godot e Notepad; dwm fica de fora
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        frame = app.Build(after, 200, 50);
        var all = frame.Regions.First(r => r.Hover == "check:all");
        app.Handle(new MouseInput(all.X + 1, all.Y, true, 0));
        Assert.Contains("Encerrar 2", Plain(Dump(app.Build(after, 200, 50))));
        app.Handle(new MouseInput(all.X + 1, all.Y, true, 0));
        Assert.DoesNotContain("Encerrar", Plain(Dump(app.Build(after, 200, 50))));
        app.Handle(new MouseInput(all.X + 1, all.Y, true, 0));
        app.Handle(new KeyInput(ConsoleKey.Escape, '\u001b'));   // limpar a busca mantem o que foi marcado
        frame = app.Build(after, 200, 50);
        Assert.Contains("Encerrar 2", Plain(Dump(frame)));
        Assert.DoesNotContain(frame.Regions, r => r.Hover == "check:all");
        app.Handle(new KeyInput(ConsoleKey.Spacebar, ' '));      // desmarca a linha selecionada (Godot, por nome)
        app.Handle(new KeyInput(ConsoleKey.DownArrow, '\0'));
        app.Handle(new KeyInput(ConsoleKey.Spacebar, ' '));      // e o Notepad
        app.Handle(new KeyInput(ConsoleKey.Home, '\0'));         // volta ao dwm
        Assert.DoesNotContain("Encerrar", Plain(Dump(app.Build(after, 200, 50))));

        // Sem nada marcado, Del encerra a linha selecionada; um processo protegido so gera aviso; Esc cancela
        app.Handle(new KeyInput(ConsoleKey.Delete, '\0'));       // dwm.exe, protegido
        Assert.Contains("essencial do Windows", Plain(Dump(app.Build(after, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.DownArrow, '\0'));    // Godot.exe
        app.Build(after, 200, 50);
        app.Handle(new KeyInput(ConsoleKey.Delete, '\0'));
        Assert.Contains("Encerra o processo Godot (16692)", Plain(Dump(app.Build(after, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.Escape, '\u001b'));
        Assert.Single(kills);
    });
}

public partial class UiTests
{
    // Toda barra de rolagem aceita arrastar o marcador: a das colunas do monitoramento e a da lista de processos.
    [Fact]
    public void ScrollBarsDrag() => WithPortuguese(() =>
    {
        var many = Enumerable.Range(1, 200).Select(i => new ProcessInfo(1000 + i, $"app{i:000}.exe", 0, i << 20, 0)).ToArray();
        var data = Data() with { Processes = Processes(many) };

        foreach (var processes in new[] { false, true })
        {
            var (app, _, _) = NewProcessApp();
            app.Build(data, 143, 20);
            if (processes) app.Handle(new KeyInput(ConsoleKey.P, 'p'));
            var frame = app.Build(data, 143, 20);
            var bar = frame.ScrollBars[0];
            Assert.Equal(0, bar.ThumbTop);

            // Pega o marcador e arrasta ate o fim da trilha: a rolagem vai junto, ate o maximo.
            app.Handle(new MouseInput(bar.X, bar.Y, true, 0));
            app.Handle(new MouseInput(bar.X, bar.Y + bar.H / 2, false, 0, Held: true));
            var middle = app.Build(data, 143, 20).ScrollBars[0];
            Assert.InRange(middle.ThumbTop, 1, bar.H - bar.ThumbSize - 1);
            app.Handle(new MouseInput(bar.X + 5, bar.Y + bar.H + 10, false, 0, Held: true));  // fora da barra continua valendo
            var end = app.Build(data, 143, 20).ScrollBars[0];
            Assert.Equal(bar.H - bar.ThumbSize, end.ThumbTop);

            // Soltar o botao encerra o arrasto: mover de novo nao rola mais.
            app.Handle(new MouseInput(bar.X, bar.Y, false, 0));
            app.Handle(new MouseInput(bar.X, bar.Y, false, 0, Held: true));
            Assert.Equal(end.ThumbTop, app.Build(data, 143, 20).ScrollBars[0].ThumbTop);
        }
    });
}

public partial class UiTests
{
    // Tela estreita: a tabela de processos rola para o lado, com barra, Shift+setas e roda horizontal.
    [Fact]
    public void ProcessTableScrollsSideways() => WithPortuguese(() =>
    {
        var data = Data() with { Processes = Processes() };
        var (app, _, _) = NewProcessApp();
        app.Build(data, 60, 30);
        app.Handle(new KeyInput(ConsoleKey.P, 'p'));
        var frame = app.Build(data, 60, 30);
        var bar = Assert.Single(frame.ScrollBars, b => b.Horizontal);
        string Head(Frame f) => Plain(Dump(f)).Split('\n').First(l => l.Contains("Memória"));
        var head = Head(frame);
        Assert.Contains("PID", head);
        Assert.DoesNotContain("GPU", head);   // GPU fica fora da janela

        // Shift+direita rola; setas sem Shift continuam trocando de aba
        for (var i = 0; i < 10; i++) app.Handle(new KeyInput(ConsoleKey.RightArrow, '\0', Shift: true));
        frame = app.Build(data, 60, 30);
        Assert.Contains("GPU", Head(frame));
        Assert.DoesNotContain("PID", Head(frame));
        Assert.Contains("80.0%", Plain(Dump(frame)));

        // O clique no titulo que entrou na janela ainda ordena pela coluna certa
        frame = app.Build(data, 60, 30);
        var gpu = frame.Regions.First(r => r.Hover == "sort:Gpu");
        Assert.InRange(gpu.X + gpu.W, 0, 60);
        app.Handle(new MouseInput(gpu.X + 1, gpu.Y, true, 0));
        Assert.Contains("GPU ▼", Plain(Dump(app.Build(data, 60, 30))));

        // Arrastar a barra horizontal ate o inicio
        bar = app.Build(data, 60, 30).ScrollBars.Single(b => b.Horizontal);
        app.Handle(new MouseInput(bar.X + bar.ThumbTop, bar.Y, true, 0));
        app.Handle(new MouseInput(0, bar.Y, false, 0, Held: true));
        app.Handle(new MouseInput(0, bar.Y, false, 0));
        frame = app.Build(data, 60, 30);
        Assert.Contains("PID", Head(frame));
        Assert.Equal(0, frame.ScrollBars.Single(b => b.Horizontal).ThumbTop);

        // Roda horizontal para a direita
        app.Handle(new MouseInput(10, 10, false, -1, Horizontal: true));
        Assert.True(app.Build(data, 60, 30).ScrollBars.Single(b => b.Horizontal).ThumbTop > 0);

        // Tela larga: sem barra horizontal
        Assert.DoesNotContain(app.Build(data, 200, 30).ScrollBars, b => b.Horizontal);
    });

    [Theory]
    [InlineData("[red]abc[/]def", 1, 3, "[red]bc[/]d")]
    [InlineData("a[[b]]c", 1, 3, "[[b]]")]
    [InlineData("[bold][on grey]xy[/]z[/]", 1, 2, "[bold on grey]y[/][bold]z[/]")]
    public void SlicesMarkup(string markup, int start, int width, string expected) =>
        Assert.Equal(expected, TuiApp.SliceMarkup(markup, start, width));
}

public partial class UiTests
{
    // Maiores consumos: um processo por recurso, acima da lista, so sem busca; seleciona e encerra igual.
    [Fact]
    public void TopConsumers() => WithPortuguese(() =>
    {
        var data = Data() with { Processes = Processes(
            new ProcessInfo(10, "ram-hog.exe", 1, 12L << 30, 0),
            new ProcessInfo(20, "cpu-hog.exe", 70, 100L << 20, 2),
            new ProcessInfo(30, "gpu-hog.exe", 3, 200L << 20, 90),
            new ProcessInfo(40, "quiet.exe", 0, 10L << 20, 0)) };
        var (app, _, kills) = NewProcessApp();
        app.Build(data, 200, 50);
        app.Handle(new KeyInput(ConsoleKey.P, 'p'));
        var frame = app.Build(data, 200, 50);
        var lines = Plain(Dump(frame)).Split('\n');
        var top = Array.FindIndex(lines, l => l.Contains("Maiores consumos"));
        var all = Array.FindIndex(lines, l => l.Contains("Todos os processos"));
        Assert.True(top > Array.FindIndex(lines, l => l.Contains("Memória")) && all == top + 4, $"{top}/{all}");
        Assert.Contains("ram-hog", lines[top + 1]);
        Assert.Contains("cpu-hog", lines[top + 2]);
        Assert.Contains("gpu-hog", lines[top + 3]);
        var listRow = lines.Skip(all + 1).First(l => l.Contains("quiet"));
        Assert.Equal(listRow.IndexOf("quiet"), lines[top + 1].IndexOf("ram-hog"));   // nome alinhado com a lista (espaco da seta)
        var header = lines.First(l => l.Contains("Memória"));
        Assert.Equal(listRow.IndexOf("quiet"), header.IndexOf("Nome"));               // e com o titulo da coluna
        Assert.Contains("48;5;", frame.Rows[top + 1]);   // celula em destaque com fundo

        // Clique marca a caixinha, como na lista; X encerra
        var lead = frame.Regions.First(r => r.Hover == "lead:Cpu");
        app.Handle(new MouseInput(lead.X + 30, lead.Y, true, 0));
        Assert.Contains("Encerrar 1", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.X, 'x'));
        Assert.Contains("cpu-hog (20)", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Equal([20], kills.Single().Select(p => p.Pid));

        // U desmarca tudo (o cpu-hog continua marcado: o encerramento falso nao tira ele da lista)
        app.Build(data, 200, 50);   // de volta a aba: os cliques valem para o quadro desenhado
        app.Handle(new KeyInput(ConsoleKey.U, 'u'));
        app.Handle(new MouseInput(lead.X + 30, lead.Y, true, 0));
        app.Handle(new MouseInput(frame.Regions.First(r => r.Hover == "lead:Gpu").X + 30, frame.Regions.First(r => r.Hover == "lead:Gpu").Y, true, 0));
        Assert.Contains("Encerrar 2", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.U, 'u'));
        Assert.DoesNotContain("Encerrar", Plain(Dump(app.Build(data, 200, 50))));

        // Com busca, a secao some
        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "hog");
        Assert.DoesNotContain("Maiores consumos", Plain(Dump(app.Build(data, 200, 50))));
    });
}

public partial class UiTests
{
    // Empilhado: processos com o mesmo nome viram um grupo, com as somas; clique ou Enter abre; a caixinha do
    // grupo marca todos; na busca os grupos ficam abertos.
    [Fact]
    public void ProcessGroups() => WithPortuguese(() =>
    {
        var data = Data() with { Processes = Processes(
            new ProcessInfo(101, "GitKraken.exe", 2, 100L << 20, 0),
            new ProcessInfo(102, "GitKraken.exe", 3, 200L << 20, 1),
            new ProcessInfo(103, "GitKraken.exe", 1, 50L << 20, 0),
            new ProcessInfo(200, "notepad.exe", 0.5, 30L << 20, 0)) };
        var (app, _, kills) = NewProcessApp();
        app.Build(data, 200, 50);
        app.Handle(new KeyInput(ConsoleKey.P, 'p'));
        var frame = app.Build(data, 200, 50);
        var screen = Plain(Dump(frame));
        var lines = screen.Split('\n');
        var all = Array.FindIndex(lines, l => l.Contains("Todos os processos"));
        var group = lines.Skip(all).First(l => l.Contains("GitKraken"));
        Assert.Contains("▼ GitKraken (3)", group);
        Assert.Contains("350 MB", group);                // soma da memoria
        Assert.Contains("6.0%", group);                  // soma da CPU
        Assert.Contains("—", group[..group.IndexOf("GitKraken")]);   // grupo: travessao no lugar do PID
        Assert.DoesNotContain(lines.Skip(all), l => l.Contains("└"));

        // Clique abre: filhos em arvore, com PID
        var row = frame.Regions.First(r => r.Hover == "row:g:gitkraken.exe" && r.W > 10);
        app.Handle(new MouseInput(row.X + 40, row.Y, true, 0));
        lines = Plain(Dump(app.Build(data, 200, 50))).Split('\n');
        Assert.Contains(lines, l => l.Contains("▲ GitKraken (3)"));
        Assert.Contains(lines, l => l.Contains("├ GitKraken") && l.Contains("102"));
        Assert.Contains(lines, l => l.Contains("└ GitKraken"));
        Assert.DoesNotContain("Encerrar", string.Join("\n", lines));   // abrir nao marca nada

        // Caixinha do grupo marca os 3; X encerra os 3
        frame = app.Build(data, 200, 50);
        var box = frame.Regions.Last(r => r.Hover == "row:g:gitkraken.exe");
        Assert.True(box.W <= 3);
        app.Handle(new MouseInput(box.X, box.Y, true, 0));
        Assert.Contains("Encerrar 3", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.X, 'x'));
        Assert.Contains("Encerra 3 processos", Plain(Dump(app.Build(data, 200, 50))));
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Equal([101, 102, 103], kills.Single().Select(p => p.Pid).Order());

        // Enter fecha o grupo selecionado
        app.Handle(new KeyInput(ConsoleKey.U, 'u'));
        app.Build(data, 200, 50);
        app.Handle(new KeyInput(ConsoleKey.Enter, '\r'));
        Assert.Contains("▼ GitKraken (3)", Plain(Dump(app.Build(data, 200, 50))));

        // Busca: grupo aberto com os que casam
        app.Handle(new KeyInput(ConsoleKey.Oem2, '/'));
        Type(app, "git");
        screen = Plain(Dump(app.Build(data, 200, 50)));
        Assert.Contains("▲ GitKraken (3)", screen);
        Assert.Contains("3 de 4 processos", screen);
    });


}
