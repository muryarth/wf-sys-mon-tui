using Spectre.Console;
using static WfSysMon.L;

namespace WfSysMon;

public enum ProcColumn { Pid, Name, Memory, Cpu, Gpu }

public enum Severity { Idle, Low, Moderate, High, Critical }

// Uma linha da lista: processo avulso, grupo (processos com o mesmo nome, empilhados como no Gerenciador de
// Tarefas) ou filho de um grupo aberto. Num grupo, Info traz as somas e Pids os processos dele.
sealed record ProcLine(string Key, ProcessInfo Info, IReadOnlyList<int> Pids, bool Group = false, bool Child = false, bool Last = false, bool Expanded = false);

// Aba Processos: gerenciador de tarefas com busca por PID ou nome, ordenacao por qualquer coluna, processos
// empilhados por nome (sempre) e o nivel de gravidade de cada consumo (cor do valor e marcador na borda da linha).
sealed partial class TuiApp
{
    const string ProcScrollKey = "procs";
    const string ProcSideKey = "procs:h";   // rolagem horizontal da tabela
    const int ProcMinName = 20;             // abaixo disso a tabela nao encolhe mais: rola para o lado
    const int MaxProcName = 48;     // nome mais largo que isso so abriria um vao ate os numeros

    string _procQuery = "";
    bool _procSearching;
    ProcColumn _procSort = ProcColumn.Cpu;
    bool _procDesc = true;
    string? _procSel;               // linha selecionada, pela chave: continua nela quando a lista muda de ordem
    List<ProcLine> _procLines = [];
    int _procMatches;               // processos que passaram pela busca
    int _procPage = 10;             // linhas visiveis, para PgUp/PgDn
    readonly HashSet<string> _procExpanded = new(StringComparer.OrdinalIgnoreCase);  // grupos abertos, pelo nome
    readonly HashSet<int> _procChecked = [];   // caixinhas marcadas, para encerrar em lote
    ProcessSnapshot? _procSnapshot;

    const int ProcCheckWidth = 4;   // "[■] "

    // Encerrar estes derruba o Windows (tela azul) ou o proprio app: ficam de fora do lote, com aviso.
    static readonly HashSet<string> CriticalProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe", "services.exe", "lsass.exe",
        "Memory Compression", "Secure System", "LsaIso.exe", "fontdrvhost.exe", "dwm.exe",
    };

    internal static bool CanKill(ProcessInfo p) =>
        p.Pid > 4 && p.Pid != Environment.ProcessId && !CriticalProcesses.Contains(p.Name);

    // ------------------------------------------------------------ Gravidade

    // Limites de moderado / alto / critico. CPU e GPU em % da maquina; memoria em % da RAM total.
    static (double Moderate, double High, double Critical) Limits(ProcColumn column) => column switch
    {
        ProcColumn.Cpu => (10, 25, 50),
        ProcColumn.Gpu => (15, 40, 70),
        _ => (4, 10, 25),
    };

    internal static Severity Grade(ProcColumn column, double value)
    {
        var (moderate, high, critical) = Limits(column);
        return value <= 0.05 ? Severity.Idle
            : value >= critical ? Severity.Critical
            : value >= high ? Severity.High
            : value >= moderate ? Severity.Moderate
            : Severity.Low;
    }

    // Ocioso some no fundo; baixo fica neutro; so o que pesa ganha cor, para o olho ir direto nele.
    static string GradeColor(Severity level) => level switch
    {
        Severity.Critical => Theme.Bad,
        Severity.High => Theme.Hot,
        Severity.Moderate => Theme.Warn,
        Severity.Low => Theme.Label,
        _ => Theme.Idle,
    };

    static double MemoryShare(ProcessInfo p, long total) => total > 0 ? p.Memory * 100.0 / total : 0;

    // ------------------------------------------------------------ Lista

    // Ordem por qualquer coluna; empates pelo nome e PID.
    static IOrderedEnumerable<T> Sorted<T>(IEnumerable<T> items, Func<T, ProcessInfo> info, ProcColumn sort, bool desc)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        IOrderedEnumerable<T> By(Func<T, double> key) => desc ? items.OrderByDescending(key) : items.OrderBy(key);
        var ordered = sort switch
        {
            ProcColumn.Pid => By(x => info(x).Pid),
            ProcColumn.Name => desc ? items.OrderByDescending(x => info(x).Name, names) : items.OrderBy(x => info(x).Name, names),
            ProcColumn.Memory => By(x => info(x).Memory),
            ProcColumn.Gpu => By(x => info(x).Gpu ?? -1),
            _ => By(x => info(x).Cpu),
        };
        return ordered.ThenBy(x => info(x).Name, names).ThenBy(x => info(x).Pid);
    }

    // Filtro (PID que comeca com os digitos, ou nome que contem o texto) e ordem, sem agrupar.
    internal static List<ProcessInfo> Arrange(IEnumerable<ProcessInfo> items, string query, ProcColumn sort, bool desc)
    {
        var q = query.Trim();
        var digits = q.Length > 0 && q.All(char.IsAsciiDigit);
        var filtered = q.Length == 0 ? items
            : items.Where(p => p.Name.Contains(q, StringComparison.OrdinalIgnoreCase)
                               || (digits && p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture).StartsWith(q, StringComparison.Ordinal)));
        return Sorted(filtered, p => p, sort, desc).ToList();
    }

    // Linhas da tela. Empilhado: processos com o mesmo nome viram um grupo com as somas, ordenado com os
    // avulsos; aberto (ou durante uma busca), os filhos vem logo abaixo, na mesma ordem.
    internal static List<ProcLine> Lines(IReadOnlyList<ProcessInfo> arranged, ProcColumn sort, bool desc, bool grouped, ISet<string> expanded, bool searching)
    {
        static ProcLine Single(ProcessInfo p) => new($"p:{p.Pid}", p, [p.Pid]);
        if (!grouped) return arranged.Select(Single).ToList();

        var nodes = arranged
            .GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.ToList())
            .Select(children => (Info: children.Count == 1 ? children[0] : Sum(children), Children: children));

        var lines = new List<ProcLine>();
        foreach (var (info, children) in Sorted(nodes, n => n.Info, sort, desc))
        {
            if (children.Count == 1)
            {
                lines.Add(Single(children[0]));
                continue;
            }
            var open = searching || expanded.Contains(info.Name);
            lines.Add(new ProcLine($"g:{info.Name.ToLowerInvariant()}", info, children.Select(c => c.Pid).ToList(), Group: true, Expanded: open));
            if (!open) continue;
            for (var i = 0; i < children.Count; i++)
                lines.Add(Single(children[i]) with { Child = true, Last = i == children.Count - 1 });
        }
        return lines;
    }

    static ProcessInfo Sum(IReadOnlyList<ProcessInfo> children) => new(
        children.Min(p => p.Pid),
        children[0].Name,
        Math.Min(children.Sum(p => p.Cpu), 100),
        children.Sum(p => p.Memory),
        children.All(p => p.Gpu is null) ? null : Math.Min(children.Sum(p => p.Gpu ?? 0), 100));

    // ------------------------------------------------------------ Tela

    void BuildProcesses(Frame frame, UiData data)
    {
        _items = [];
        var layout = PlanColumns(frame.Width, frame.Height);
        var left = layout[0].X;
        var total = layout[^1].X + layout[^1].Width - left;
        var y = BuildTop(frame, data, left, total, out var languageX, out var languageY);

        var w = Math.Min(total - 1, ProcTableWidth(total - 1));
        var x = left + Math.Max((total - 1 - w) / 2, 0);
        var snap = data.Processes;

        // A lista vem antes da linha de busca, que mostra quantos passaram pelo filtro e quantos estao marcados.
        if (snap is not null)
        {
            _procSnapshot = snap;
            _procChecked.IntersectWith(snap.Items.Select(p => p.Pid));  // processos que ja terminaram saem da selecao
            var arranged = Arrange(snap.Items, _procQuery, _procSort, _procDesc);
            _procMatches = arranged.Count;
            _procLines = Lines(arranged, _procSort, _procDesc, grouped: true, _procExpanded, _procQuery.Trim().Length > 0);
        }

        // Busca e resumo
        if (y < frame.Height)
        {
            BuildSearchRow(frame, y, x, w, snap);
            y += 2;
        }

        if (snap is null)
        {
            if (y < frame.Height) Put(frame, y, x, w, Line(Dashboard.Loading(T("lendo processos", "reading processes")), w));
            if (_languageOpen) BuildLanguageList(frame, languageX, languageY + 1);
            return;
        }

        // Tela estreita: a tabela fica com a largura minima e a janela w mostra um trecho dela, que rola para o lado.
        var tableWidth = Math.Max(w, ProcFixedWidth() + ProcMinName);
        var side = tableWidth - w;
        var sideOffset = side > 0 ? Math.Clamp(_scroll.GetValueOrDefault(ProcSideKey), 0, side) : 0;
        _scroll[ProcSideKey] = sideOffset;
        var cols = ProcLayout(tableWidth);

        // Cabecalho clicavel: ordena pela coluna; de novo, inverte.
        if (y < frame.Height) BuildProcHeader(frame, y++, x, w, sideOffset, cols);

        var (hints, legend) = ProcFooter(snap);
        var footerRows = frame.Height < 16 ? 0
            : Screen.CellWidth(Markup.Remove(hints)) + Screen.CellWidth(Markup.Remove(legend)) + 3 <= w || frame.Height < 24 ? 2 : 3;
        var sideBar = side > 0 ? 1 : 0;
        var visible = Math.Max(frame.Height - y - footerRows - sideBar, 1);

        // Maiores consumos: um processo por recurso, so sem busca e se a lista ainda ficar com espaco.
        var leaders = _procQuery.Trim().Length == 0 ? Leaders(snap) : [];
        var showLeaders = leaders.Count > 0 && visible - leaders.Count - 2 >= 5;
        if (showLeaders)
        {
            Put(frame, y++, x, w, Line(SectionRule(T("Maiores consumos", "Top consumers"), w), w));
            foreach (var (column, p) in leaders)
            {
                var key = $"lead:{column}";
                var line = new ProcLine($"p:{p.Pid}", p, [p.Pid]);
                Put(frame, y, x, w, Line(SliceMarkup(ProcRow(line, cols, snap, line.Key == _procSel, _hover == key, column), sideOffset, w), w));
                var lineKey = line.Key;
                var pid = p.Pid;
                frame.Regions.Add(new HitArea(x, y, w, 1, () => { _procSel = lineKey; ToggleChecks([pid]); }, key));
                y++;
            }
            Put(frame, y++, x, w, Line(SectionRule(T("Todos os processos", "All processes"), w), w));
            visible -= leaders.Count + 2;
        }
        _procPage = visible;

        // Selecao que saiu da lista (busca, grupo fechado, processo encerrado) volta para a primeira linha,
        // a menos que esteja num dos maiores consumos, onde continua a vista.
        var index = _procLines.FindIndex(l => l.Key == _procSel);
        var inLeaders = showLeaders && leaders.Any(l => $"p:{l.Process.Pid}" == _procSel);
        if (index < 0 && !inLeaders && _procLines.Count > 0)
        {
            _procSel = _procLines[0].Key;
            index = 0;
        }

        var max = Math.Max(_procLines.Count - visible, 0);
        var offset = Math.Clamp(_scroll.GetValueOrDefault(ProcScrollKey), 0, max);
        if (_procKeepSelectionVisible && index >= 0)
        {
            if (index < offset) offset = index;
            else if (index >= offset + visible) offset = index - visible + 1;
        }
        _procKeepSelectionVisible = false;
        _scroll[ProcScrollKey] = offset;
        frame.Columns.Add(new ColumnView(ProcScrollKey, x, y, w, visible, _procLines.Count));

        if (_procLines.Count == 0)
        {
            Put(frame, y, x, w, Line($"  [{Theme.Unit}]{T("Nenhum processo encontrado para", "No process matches")}[/] [bold]{Markup.Escape(_procQuery)}[/]", w));
        }

        for (var i = 0; i < visible && y + i < frame.Height; i++)
        {
            var row = offset + i;
            if (row >= _procLines.Count) break;
            var line = _procLines[row];
            var key = RowKey(line.Key);
            Put(frame, y + i, x, w, Line(SliceMarkup(ProcRow(line, cols, snap, line.Key == _procSel, _hover == key), sideOffset, w), w));

            // Processo: clicar seleciona e marca ou desmarca a caixinha. Grupo: clicar abre ou fecha; a caixinha
            // dele marca ou desmarca todos os processos do grupo.
            var captured = line;
            if (line.Group)
            {
                frame.Regions.Add(new HitArea(x, y + i, w, 1, () => { _procSel = captured.Key; ToggleGroup(captured); }, key));
                var boxFrom = Math.Max(2 - sideOffset, 0);
                var boxTo = Math.Min(5 - sideOffset, w);
                if (boxTo > boxFrom)
                    frame.Regions.Add(new HitArea(x + boxFrom, y + i, boxTo - boxFrom, 1, () => { _procSel = captured.Key; ToggleChecks(captured.Pids); }, key));
            }
            else
            {
                frame.Regions.Add(new HitArea(x, y + i, w, 1, () => { _procSel = captured.Key; ToggleChecks(captured.Pids); }, key));
            }
        }

        DrawScrollBar(frame, ProcScrollKey, x + w, y, visible, _procLines.Count, offset);
        if (side > 0) DrawHScrollBar(frame, ProcSideKey, x, y + visible, w, tableWidth, sideOffset);

        // Rodape: teclas e legenda na mesma linha se couberem; senao, legenda embaixo (ou fora, em tela baixa).
        if (footerRows == 2)
        {
            var lw = Screen.CellWidth(Markup.Remove(legend));
            Put(frame, frame.Height - 1, x, w, Line(hints, w));
            if (Screen.CellWidth(Markup.Remove(hints)) + lw + 3 <= w)
                Put(frame, frame.Height - 1, x + w - lw, lw + 1, Line(legend, lw + 1), erase: false);
        }
        else if (footerRows == 3)
        {
            Put(frame, frame.Height - 2, x, w, Line(hints, w));
            Put(frame, frame.Height - 1, x, w, Line(legend, w));
        }

        if (_languageOpen) BuildLanguageList(frame, languageX, languageY + 1);
    }

    bool _procKeepSelectionVisible;

    void BuildSearchRow(Frame frame, int y, int x, int w, ProcessSnapshot? snap)
    {
        const int fieldWidth = 32;
        var hover = _hover == "proc:search";
        var bg = _procSearching ? Theme.Highlight : hover ? Theme.FoldHover : Theme.Fold;
        var text = _procQuery.Length > 0 ? _procQuery : _procSearching ? "" : T("PID ou nome", "PID or name");
        var style = _procQuery.Length > 0 ? $"bold {Theme.Value}" : Theme.Unit;
        if (Screen.CellWidth(text) > fieldWidth - 3) text = "…" + text[^(fieldWidth - 4)..];
        var cursor = _procSearching ? $"[{Theme.Clock} on {bg}]▌[/]" : $"[on {bg}] [/]";
        var field = $"[on {bg}] [/][{style} on {bg}]{Markup.Escape(text)}[/]{cursor}[on {bg}]{new string(' ', Math.Max(fieldWidth - 2 - Screen.CellWidth(text), 0))}[/]";

        var label = $"[{Theme.Label}]{T("Buscar", "Search")}[/] ";  // o atalho "/" ja esta no rodape
        var labelWidth = Screen.CellWidth(Markup.Remove(label));
        Put(frame, y, x, w, Line(label + field, w));
        frame.Regions.Add(new HitArea(x, y, labelWidth + fieldWidth, 1, StartProcSearch, "proc:search"));

        if (snap is null) return;

        // Com caixinhas marcadas, o botao de encerrar em lote aparece logo depois da busca.
        var bx = x + labelWidth + fieldWidth + 3;
        if (_procChecked.Count > 0)
        {
            var hoverKill = _hover == "proc:kill";
            var button = $" {T($"Encerrar {_procChecked.Count}", $"End {_procChecked.Count}")} ";
            var bw = Screen.CellWidth(button);
            Put(frame, y, bx, bw + 1, Line($"[bold white on {(hoverKill ? "red1" : "red3")}]{Markup.Escape(button)}[/]", bw + 1), erase: false);
            frame.Regions.Add(new HitArea(bx, y, bw, 1, ConfirmKillProcesses, "proc:kill"));
            Put(frame, y, bx + bw + 1, 4, Line(Dashboard.Key("X"), 4), erase: false);
            bx += bw + 5;
        }

        var count = _procQuery.Length == 0
            ? T($"{snap.Items.Count} processos", $"{snap.Items.Count} processes")
            : T($"{_procMatches} de {snap.Items.Count} processos", $"{_procMatches} of {snap.Items.Count} processes");
        var summary = $"[{Theme.Label}]{count}[/]";  // o relogio ja esta no topo
        if (_procQuery.Length > 0) summary = $"{Dashboard.Key("Esc")} [{Theme.Unit}]{T("limpa", "clears")}[/]   " + summary;
        var sw = Screen.CellWidth(Markup.Remove(summary));
        if (bx - x + 2 + sw <= w)
            Put(frame, y, x + w - sw, sw + 1, Line(summary, sw + 1), erase: false);
    }

    sealed record ProcCols(int Name, int Cpu, int Memory, int Gpu);

    const int ProcPidWidth = 7;
    const int ProcGap = 3;

    // Memoria: quantidade em uso e % da RAM total, lado a lado ("1.08 GB   3.2%"); CPU e GPU: so a %.
    const int ProcMemAmount = 9, ProcMemShare = 6, ProcMemWidth = ProcMemAmount + 2 + ProcMemShare;
    const int ProcPctWidth = 6;

    static int ProcFixedWidth() =>
        2 + ProcCheckWidth + ProcPidWidth + ProcGap * 4 + ProcMemWidth + ProcPctWidth * 2 + 1;

    // A tabela nao passa do que precisa: centralizada, em vez de esticar o nome pela tela toda.
    static int ProcTableWidth(int available) => ProcFixedWidth() + MaxProcName;

    // O nome fica com o que sobra, ate MaxProcName.
    static ProcCols ProcLayout(int w) =>
        new(Math.Clamp(w - ProcFixedWidth(), 8, MaxProcName), ProcPctWidth, ProcMemWidth, ProcPctWidth);

    // Cor de cada coluna, a mesma dos paineis de hardware: e ela que "colore a sintaxe" da tabela.
    static string Accent(ProcColumn column) => column switch
    {
        ProcColumn.Memory => Theme.Memory,
        ProcColumn.Cpu => Theme.Cpu,
        ProcColumn.Gpu => Theme.Gpu,
        _ => Theme.Clock,
    };

    static string RowKey(string lineKey) => $"row:{lineKey}";

    // Processos que a busca mostra (os de grupos tambem).
    IEnumerable<int> VisiblePids() => _procLines.SelectMany(l => l.Pids).Distinct();

    // Selecionar todos so vale com a busca ativa: sem filtro, marcaria o PC inteiro.
    bool CanCheckAll => _procQuery.Trim().Length > 0 && _procLines.Count > 0;

    // view: largura da janela; side: quanto a tabela rolou para o lado. Os cliques acompanham o recorte.
    void BuildProcHeader(Frame frame, int y, int x, int view, int side, ProcCols cols)
    {
        void Region(int rx, int rw, Action action, string key)
        {
            var from = Math.Max(rx - side, 0);
            var to = Math.Min(rx - side + rw, view);
            if (to > from) frame.Regions.Add(new HitArea(x + from, y, to - from, 1, action, key));
        }

        var parts = new List<(ProcColumn Column, string Label, int Width, bool Right)>
        {
            (ProcColumn.Pid, "PID", ProcPidWidth, true),
            (ProcColumn.Name, T("Nome", "Name"), cols.Name, false),
            (ProcColumn.Memory, T("Memória", "Memory"), cols.Memory, true),   // numeros alinhados a direita: titulo tambem
            (ProcColumn.Cpu, "CPU", cols.Cpu, true),
            (ProcColumn.Gpu, "GPU", cols.Gpu, true),   // sem contadores, as linhas mostram "—"
        };

        // Barra do cabecalho num tom mais claro que as linhas; cada titulo na cor da sua coluna. Cada coluna e
        // um segmento com uma celula de folga de cada lado (as 3 celulas entre colunas viram folga, divisa,
        // folga): o destaque da coluna que ordena e o hover pintam o segmento inteiro, sem nada cortado.
        var head = Theme.TableHead;
        var text = $"[on {head}]  [/]";
        if (CanCheckAll)
        {
            var pids = VisiblePids().ToList();
            var marked = pids.Count(_procChecked.Contains);
            var mark = marked == 0 ? " " : marked == pids.Count ? "■" : "-";
            var allBg = _hover == "check:all" ? Theme.TableHeadHover : head;
            text += $"[{Theme.Value} on {allBg}][[[/][bold {Theme.Clock} on {allBg}]{mark}[/][{Theme.Value} on {allBg}]]][/]";
            Region(2, 3, ToggleAllProcChecks, "check:all");
        }
        else text += $"[on {head}]   [/]";

        var cx = 2 + ProcCheckWidth;       // onde comeca o conteudo da coluna; o segmento comeca uma celula antes
        for (var i = 0; i < parts.Count; i++)
        {
            var (column, label, width, right) = parts[i];
            var key = $"sort:{column}";
            var active = column == _procSort;
            var accent = Accent(column);
            var titleColor = column is ProcColumn.Pid or ProcColumn.Name ? Theme.Value : accent;
            var title = active ? $"{label} {(_procDesc ? "▼" : "▲")}" : label;
            if (column == ProcColumn.Name) title = "  " + title;   // espaco da seta dos grupos: titulo alinhado com os nomes
            if (Screen.CellWidth(title) > width) title = label;   // coluna estreita: so o titulo, o fundo ja diz
            var pad = new string(' ', Math.Max(width - Screen.CellWidth(title), 0));
            var content = right ? pad + title : title + pad;
            var segment = active
                ? $"[bold black on {accent}] {Markup.Escape(content)} [/]"
                : $"[bold {titleColor} on {(_hover == key ? Theme.TableHeadHover : head)}] {Markup.Escape(content)} [/]";
            text += segment;

            var col = column;
            Region(cx - 1, width + 2, () => SortProcesses(col), key);
            cx += width;
            if (i < parts.Count - 1)
            {
                text += $"[on {head}]{new string(' ', ProcGap - 2)}[/]";
                cx += ProcGap;
            }
        }
        var used = Math.Min(cx + 1 - side, view);
        Put(frame, y, x, Math.Max(used, 1) + 1, Line(SliceMarkup(text, side, Math.Max(used, 1)), Math.Max(used, 1) + 1));
    }

    // O processo que mais consome cada recurso. GPU so entra com os contadores disponiveis.
    static List<(ProcColumn Column, ProcessInfo Process)> Leaders(ProcessSnapshot snap)
    {
        var list = new List<(ProcColumn, ProcessInfo)>();
        if (snap.Items.Count == 0) return list;
        list.Add((ProcColumn.Memory, snap.Items.MaxBy(p => p.Memory)!));
        list.Add((ProcColumn.Cpu, snap.Items.MaxBy(p => p.Cpu)!));
        if (snap.GpuAvailable) list.Add((ProcColumn.Gpu, snap.Items.MaxBy(p => p.Gpu ?? 0)!));
        return list;
    }

    // Divisoria com titulo: "── Maiores consumos ──────".
    static string SectionRule(string title, int width)
    {
        var rest = Math.Max(width - Screen.CellWidth(title) - 5, 0);
        return $"[{Theme.PanelBorder}]──[/] [bold {Theme.Label}]{Markup.Escape(title)}[/] [{Theme.PanelBorder}]{new string('─', rest)}[/]";
    }

    // lead: a coluna que esta linha lidera, nos maiores consumos; a celula dela ganha fundo colorido.
    string ProcRow(ProcLine line, ProcCols cols, ProcessSnapshot snap, bool selected, bool hovered, ProcColumn? lead = null)
    {
        var p = line.Info;
        // Selecionada: fundo mais forte; com o ponteiro em cima: um tom so, para o olho seguir a linha.
        var bg = selected ? Theme.RowSelected : hovered ? Theme.RowHover : "";
        var on = bg.Length > 0 ? $" on {bg}" : "";
        string Seg(string text, string style) => $"[{style}{on}]{Markup.Escape(text)}[/]";
        string Gap(int n) => bg.Length > 0 ? $"[on {bg}]{new string(' ', n)}[/]" : new string(' ', n);

        var memShare = MemoryShare(p, snap.TotalMemory);
        var cpuLevel = Grade(ProcColumn.Cpu, p.Cpu);
        var memLevel = Grade(ProcColumn.Memory, memShare);
        var gpuLevel = p.Gpu is { } g ? Grade(ProcColumn.Gpu, g) : Severity.Idle;
        var worst = new[] { cpuLevel, memLevel, gpuLevel }.Max();

        // Marcador na borda: a linha inteira ja avisa quando algum recurso passou do moderado.
        var marker = worst >= Severity.Moderate ? Seg("▌", GradeColor(worst)) + Gap(1) : Gap(2);

        // Nome: sem o ".exe", em branco; negrito na linha selecionada ou pesada. Empilhado:
        // grupo com seta e quantidade, filhos em arvore, avulsos alinhados com os nomes dos grupos.
        var prefix = "";
        var prefixStyle = Theme.Clock;
        var suffix = "";
        if (line.Group)
        {
            prefix = $"{FoldArrow(collapsed: !line.Expanded, sideways: false)} ";   // como as secoes em uma coluna: ▼ abre, ▲ recolhe
            suffix = $" ({line.Pids.Count})";
        }
        else if (line.Child)
        {
            prefix = line.Last ? "  └ " : "  ├ ";
            prefixStyle = Theme.PanelBorder;
        }
        else
        {
            prefix = "  ";   // espaco da seta: nomes alinhados com os grupos, inclusive nos maiores consumos
        }
        var room = Math.Max(cols.Name - prefix.Length - suffix.Length, 1);
        var fitted = Fit(ShownName(p.Name), room);
        var stemStyle = selected || worst >= Severity.High || line.Group ? $"bold {Theme.Value}" : Theme.Value;
        var nameCell = Seg(prefix, prefixStyle)
            + Seg(fitted, stemStyle)
            + Seg(suffix, Theme.Label)
            + Gap(Math.Max(cols.Name - prefix.Length - Screen.CellWidth(fitted) - suffix.Length, 0));

        // Valor: numero na cor da coluna (ou da gravidade, a partir de moderado), unidade apagada.
        // Fundo da celula em destaque: a cor da coluna ou, a partir de moderado, a da gravidade.
        string LeadColor(Severity level, ProcColumn column) => level >= Severity.Moderate ? GradeColor(level) : Accent(column);

        string Metric(string number, string unit, ProcColumn column, Severity level, int valueWidth)
        {
            var pad = Math.Max(valueWidth - number.Length - unit.Length, 0);
            if (lead == column)
            {
                var c = LeadColor(level, column);
                return $"[on {c}]{new string(' ', pad)}[/][bold black on {c}]{Markup.Escape(number)}[/][black on {c}]{Markup.Escape(unit)}[/]";
            }
            var color = level >= Severity.Moderate ? GradeColor(level) : level == Severity.Idle ? Theme.Idle : Accent(column);
            var numberStyle = level >= Severity.Moderate ? $"bold {color}" : color;
            return Gap(pad) + Seg(number, numberStyle) + Seg(unit, level == Severity.Idle ? Theme.Idle : Theme.Unit);
        }

        string Missing(int width) => Seg("—".PadLeft(width), Theme.Unit);

        var (memNumber, memUnit) = BytesParts(p.Memory);
        var memory = Metric(memNumber, memUnit, ProcColumn.Memory, memLevel, ProcMemAmount)
                     + (lead == ProcColumn.Memory ? $"[on {LeadColor(memLevel, ProcColumn.Memory)}]  [/]" : Gap(2))
                     + Metric($"{memShare:F1}", "%", ProcColumn.Memory, memLevel, ProcMemShare);
        var gpu = p.Gpu is { } gv ? Metric($"{gv:F1}", "%", ProcColumn.Gpu, gpuLevel, ProcPctWidth) : Missing(ProcPctWidth);

        // Caixinha: num grupo, cheia com todos os processos marcados e "-" com parte deles.
        var marked = line.Pids.Count(_procChecked.Contains);
        var box = (marked == 0
            ? Seg("[ ]", hovered || selected ? Theme.Label : Theme.Idle)
            : Seg("[", Theme.Clock) + Seg(marked == line.Pids.Count ? "■" : "-", $"bold {Theme.Clock}") + Seg("]", Theme.Clock)) + Gap(1);

        var pid = line.Group ? "—" : p.Pid.ToString(System.Globalization.CultureInfo.InvariantCulture);   // grupo: varios PIDs
        return marker + box
            + Seg(pid.PadLeft(ProcPidWidth), Theme.Pid) + Gap(ProcGap)
            + nameCell + Gap(ProcGap)
            + memory + Gap(ProcGap)
            + Metric($"{p.Cpu:F1}", "%", ProcColumn.Cpu, cpuLevel, ProcPctWidth) + Gap(ProcGap)
            + gpu + Gap(1);
    }

    // Teclas e legenda do rodape.
    (string Hints, string Legend) ProcFooter(ProcessSnapshot snap)
    {
        string Hint(string key, string text) => $"{Dashboard.Key(key)} [{Theme.Unit}]{Markup.Escape(text)}[/]";
        var hints = string.Join("  ",
            Hint("/", T("buscar", "search")),
            Hint("1-5", T("ordenar", "sort")),
            Hint("Enter", T("abrir grupo", "open group")),
            Hint(T("Espaço", "Space"), T("marcar", "check")),
            Hint("U", T("desmarcar tudo", "uncheck all")),
            Hint("X", T("encerrar", "end task")));  // Del tambem encerra, mas X fica a mao, junto das outras teclas

        // Normal: cada coluna na sua cor. A partir de moderado, a cor da gravidade toma o lugar.
        string Dot(Severity level, string name) => $"[{GradeColor(level)}]■[/] [{Theme.Unit}]{name}[/]";
        var legend = string.Join("  ",
            $"[{Theme.Memory}]■[/][{Theme.Cpu}]■[/][{Theme.Gpu}]■[/] [{Theme.Unit}]{T("normal", "normal")}[/]",
            Dot(Severity.Moderate, T("moderado", "moderate")),
            Dot(Severity.High, T("alto", "high")),
            Dot(Severity.Critical, T("crítico", "critical")));
        return (hints, legend);
    }

    // Recorta um trecho de markup do Spectre por celulas (de start, com width celulas), mantendo os estilos.
    // Serve para a rolagem horizontal: a linha e montada inteira e so a janela visivel vai para a tela.
    internal static string SliceMarkup(string markup, int start, int width)
    {
        if (start <= 0 && Screen.CellWidth(Markup.Remove(markup)) <= width) return markup;
        var end = start + width;
        var stack = new List<string>();
        var sb = new System.Text.StringBuilder();
        string? open = null;   // estilo do trecho que esta sendo escrito
        var col = 0;

        void Emit(char ch)
        {
            var w = Screen.CellWidth(ch.ToString());
            if (col >= start && col + w <= end)
            {
                var style = string.Join(" ", stack);
                if (style != open)
                {
                    if (!string.IsNullOrEmpty(open)) sb.Append("[/]");
                    if (style.Length > 0) sb.Append('[').Append(style).Append(']');
                    open = style;
                }
                sb.Append(ch switch { '[' => "[[", ']' => "]]", _ => ch.ToString() });
            }
            col += w;
        }

        for (var i = 0; i < markup.Length && col < end; i++)
        {
            var ch = markup[i];
            if (ch == '[' && i + 1 < markup.Length && markup[i + 1] == '[') { Emit('['); i++; continue; }
            if (ch == ']' && i + 1 < markup.Length && markup[i + 1] == ']') { Emit(']'); i++; continue; }
            if (ch == '[')
            {
                var close = markup.IndexOf(']', i + 1);
                if (close < 0) break;
                var tag = markup[(i + 1)..close];
                if (tag == "/") { if (stack.Count > 0) stack.RemoveAt(stack.Count - 1); }
                else stack.Add(tag);
                i = close;
                continue;
            }
            Emit(ch);
        }
        if (!string.IsNullOrEmpty(open)) sb.Append("[/]");
        return sb.ToString();
    }

    // Nome na tela, sem o ".exe": "chrome" em vez de "chrome.exe". A busca casa com o nome inteiro.
    internal static string ShownName(string name) =>
        name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && name.Length > 4 ? name[..^4] : name;

    static string Fit(string text, int width) =>
        Screen.CellWidth(text) <= width ? text : text[..Math.Max(width - 1, 0)] + "…";

    static (string Number, string Unit) BytesParts(long bytes) => bytes >= 1L << 30
        ? ($"{bytes / (double)(1L << 30):F2}", " GB")
        : ($"{bytes / (double)(1L << 20):F0}", " MB");

    // ------------------------------------------------------------ Comandos

    void SortProcesses(ProcColumn column)
    {
        if (_procSort == column) _procDesc = !_procDesc;
        else
        {
            _procSort = column;
            _procDesc = column is not (ProcColumn.Pid or ProcColumn.Name);  // numeros: maior primeiro; texto: A-Z
        }
        _procKeepSelectionVisible = true;
        Dirty = true;
    }

    void StartProcSearch()
    {
        _procSearching = true;
        Dirty = true;
    }

    void MoveProcSelection(int step)
    {
        if (_procLines.Count == 0) return;
        var index = Math.Max(_procLines.FindIndex(l => l.Key == _procSel), 0);
        index = Math.Clamp(index + step, 0, _procLines.Count - 1);
        _procSel = _procLines[index].Key;
        _procKeepSelectionVisible = true;
        Dirty = true;
    }

    // true: a tecla foi tratada aqui; false: segue para as teclas gerais das abas.
    bool HandleProcessKey(KeyInput input)
    {
        switch (input.Key)
        {
            case ConsoleKey.LeftArrow when input.Shift: Scroll(ProcSideKey, -4); return true;    // sem Shift, as setas trocam de aba
            case ConsoleKey.RightArrow when input.Shift: Scroll(ProcSideKey, 4); return true;
            case ConsoleKey.UpArrow: MoveProcSelection(-1); return true;
            case ConsoleKey.DownArrow: MoveProcSelection(1); return true;
            case ConsoleKey.PageUp: MoveProcSelection(-_procPage + 1); return true;
            case ConsoleKey.PageDown: MoveProcSelection(_procPage - 1); return true;
            case ConsoleKey.Home: MoveProcSelection(-_procLines.Count); return true;
            case ConsoleKey.End: MoveProcSelection(_procLines.Count); return true;
        }

        // Ctrl+Backspace apaga a ultima palavra da busca; Ctrl+Delete apaga tudo. Valem com o campo fechado
        // tambem, e nunca chegam ao Del de encerrar processos.
        if (input.Ctrl && input.Key is ConsoleKey.Backspace or ConsoleKey.Delete)
        {
            _procQuery = input.Key == ConsoleKey.Delete ? "" : DeleteLastWord(_procQuery);
            _procKeepSelectionVisible = true;
            Dirty = true;
            return true;
        }

        if (_procSearching)
        {
            switch (input.Key)
            {
                case ConsoleKey.Enter: _procSearching = false; break;
                case ConsoleKey.Escape:
                    _procSearching = false;
                    _procQuery = "";
                    break;
                case ConsoleKey.Backspace:
                    if (_procQuery.Length > 0) _procQuery = _procQuery[..^1];
                    break;
                case ConsoleKey.V when input.Char == '\u0016':
                    if (ClipboardText.Read() is { } pasted) AddProcQuery(pasted);
                    break;
                default:
                    if (input.Char >= ' ' && input.Char != '\u007f') AddProcQuery(input.Char.ToString());
                    break;
            }
            _procKeepSelectionVisible = true;
            Dirty = true;
            return true;
        }

        switch (input.Key)
        {
            case ConsoleKey.Spacebar:
                if (SelectedLine() is { } line) ToggleChecks(line.Pids);
                return true;
            case ConsoleKey.Enter:
                if (SelectedLine() is { Group: true } group) ToggleGroup(group);
                return true;
            case ConsoleKey.Delete or ConsoleKey.X: ConfirmKillProcesses(); return true;
            case ConsoleKey.U:   // desmarca tudo, inclusive o que a busca esconde
                _procChecked.Clear();
                Dirty = true;
                return true;
            case ConsoleKey.Oem2 or ConsoleKey.Divide or ConsoleKey.F: StartProcSearch(); return true;
            case ConsoleKey.Escape when _procQuery.Length > 0:
                _procQuery = "";
                Dirty = true;
                return true;
            case ConsoleKey.D1 or ConsoleKey.NumPad1: SortProcesses(ProcColumn.Pid); return true;
            case ConsoleKey.D2 or ConsoleKey.NumPad2: SortProcesses(ProcColumn.Name); return true;
            case ConsoleKey.D3 or ConsoleKey.NumPad3: SortProcesses(ProcColumn.Memory); return true;
            case ConsoleKey.D4 or ConsoleKey.NumPad4: SortProcesses(ProcColumn.Cpu); return true;
            case ConsoleKey.D5 or ConsoleKey.NumPad5: SortProcesses(ProcColumn.Gpu); return true;
        }

        // "/" chega com outro codigo de tecla em alguns layouts (ABNT2, p.ex.): vale pelo caractere.
        if (input.Char == '/')
        {
            StartProcSearch();
            return true;
        }
        return false;
    }

    ProcLine? SelectedLine() => _procLines.FirstOrDefault(l => l.Key == _procSel);

    // Marca todos (ou, se ja estavam todos marcados, desmarca): um processo, ou os de um grupo.
    void ToggleChecks(IReadOnlyList<int> pids)
    {
        if (pids.All(_procChecked.Contains)) _procChecked.ExceptWith(pids);
        else _procChecked.UnionWith(pids);
        Dirty = true;
    }

    void ToggleGroup(ProcLine group)
    {
        if (_procQuery.Trim().Length > 0) return;   // na busca os grupos ficam sempre abertos
        if (!_procExpanded.Remove(group.Info.Name)) _procExpanded.Add(group.Info.Name);
        Dirty = true;
    }

    void ToggleAllProcChecks()
    {
        if (!CanCheckAll) return;
        var pids = VisiblePids().ToList();
        if (pids.All(_procChecked.Contains)) _procChecked.ExceptWith(pids);
        else _procChecked.UnionWith(pids);
        Dirty = true;
    }

    // Encerra os marcados ou, sem nenhum marcado, a linha selecionada. Sempre pede confirmacao.
    void ConfirmKillProcesses()
    {
        if (_procSnapshot is not { } snap || actions.KillProcesses is not { } kill) return;
        var targets = _procChecked.Count > 0
            ? snap.Items.Where(p => _procChecked.Contains(p.Pid)).ToList()
            : SelectedLine() is { } line ? snap.Items.Where(p => line.Pids.Contains(p.Pid)).ToList()
            : _procSel is { } key && key.StartsWith("p:") && int.TryParse(key[2..], out var pid) ? snap.Items.Where(p => p.Pid == pid).ToList()
            : [];
        if (targets.Count == 0) return;

        var allowed = targets.Where(CanKill).OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ToList();
        var blocked = targets.Where(p => !CanKill(p)).ToList();
        if (allowed.Count == 0)
        {
            Say(T("Processo essencial do Windows (ou o próprio monitor): não pode ser encerrado daqui.", "Essential Windows process (or the monitor itself): it cannot be ended from here."));
            return;
        }

        const int shown = 8;
        var names = string.Join(", ", allowed.Take(shown).Select(p => $"{ShownName(p.Name)} ({p.Pid})"))
                    + (allowed.Count > shown ? T($" e mais {allowed.Count - shown}", $" and {allowed.Count - shown} more") : "");
        var lines = new List<string>
        {
            allowed.Count == 1
                ? T($"Encerra o processo {names}.", $"Ends the process {names}.")
                : T($"Encerra {allowed.Count} processos: {names}.", $"Ends {allowed.Count} processes: {names}."),
            T("O que não foi salvo nesses programas se perde. Processos de outro usuário ou do sistema podem pedir que o monitor rode como administrador.",
              "Anything unsaved in these programs is lost. Processes of another user or of the system may require running the monitor as administrator."),
        };
        if (blocked.Count > 0)
            lines.Add(T($"Ficam de fora, por serem essenciais ao Windows: {string.Join(", ", blocked.Select(p => ShownName(p.Name)))}.",
                        $"Left out because they are essential to Windows: {string.Join(", ", blocked.Select(p => ShownName(p.Name)))}."));

        Confirm([.. lines], () => kill(allowed, failure =>
        {
            // A selecao nao e mexida aqui (outra thread): a proxima leitura ja tira o que terminou, e o que
            // falhou continua marcado para tentar de novo.
            Say(failure ?? (allowed.Count == 1
                ? T($"{ShownName(allowed[0].Name)} encerrado.", $"{ShownName(allowed[0].Name)} ended.")
                : T($"{allowed.Count} processos encerrados.", $"{allowed.Count} processes ended.")));
        }));
    }

    // Como no Windows: apaga os espacos do fim e a palavra antes deles. Pontos, hifens e sublinhados
    // tambem separam palavras, para "steamwebhelper.exe" sair em dois passos.
    internal static string DeleteLastWord(string text)
    {
        static bool Separator(char ch) => char.IsWhiteSpace(ch) || ch is '.' or '-' or '_';
        var end = text.Length;
        while (end > 0 && Separator(text[end - 1])) end--;
        while (end > 0 && !Separator(text[end - 1])) end--;
        return text[..end];
    }

    void AddProcQuery(string text)
    {
        _procQuery += new string(text.Where(ch => !char.IsControl(ch)).ToArray());
        if (_procQuery.Length > 64) _procQuery = _procQuery[..64];
    }
}
