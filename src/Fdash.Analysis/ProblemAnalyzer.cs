using System.Text.Json;
using Fdash.Collector;
using Microsoft.Extensions.Options;

namespace Fdash.Analysis;

/// <summary>
/// Ein erkanntes Problem. <paramref name="Severity"/> ist 0..1 und dient nur der
/// Rangfolge — die Begruendung steht im Detail, damit ein Leser (Mensch oder
/// Modell) die Einordnung nachvollziehen kann statt einer Zahl glauben zu muessen.
/// </summary>
public sealed record Problem {
    public string Domain { get; init; } = "";
    public double Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? Suggestion { get; init; }
    public string? Surface { get; init; }
    public List<string> Items { get; init; } = new List<string>();
}

/// <summary>
/// Sammelt die Probleme aller Domaenen und sortiert sie nach Schwere.
///
/// Das ist die Antwort auf "wo hakt es gerade" in einem Aufruf. Bisher musste
/// man sich das aus vier Panels zusammenreimen; die Wurzelanalyse gab es
/// ueberhaupt nur im Frontend.
///
/// Laeuft im Collector nach jedem Snapshot und wird als abgeleiteter Job
/// <c>problems</c> veroeffentlicht — Dashboard und MCP sehen damit garantiert
/// dieselbe Bewertung.
/// </summary>
public sealed class ProblemAnalyzer {
    private readonly SnapshotView view;
    private readonly CollectorOptions options;

    /// <summary>Pro Domaene und Oberflaeche nicht mehr als das melden.</summary>
    private const int MaxPerDomain = 10;

    public ProblemAnalyzer(SnapshotView view, IOptions<CollectorOptions> options) {
        this.view = view;
        this.options = options.Value;
    }

    public List<Problem> Analyze() {
        List<Problem> problems = new List<Problem>();

        IReadOnlyList<string> surfaces = view.Surfaces;
        if(surfaces.Count == 0) surfaces = new[] { view.PrimarySurface };

        foreach(string surface in surfaces) {
            shortages(surface, problems);
            power(surface, problems);
            resources(surface, problems);
            robots(surface, problems);
            fluids(surface, problems);
            stations(surface, problems);
        }

        stalls(problems);
        trains(problems);
        platforms(problems);
        research(problems);
        alerts(problems);

        problems.Sort((a, b) => {
            int c = b.Severity.CompareTo(a.Severity);
            return c != 0 ? c : string.CompareOrdinal(a.Title, b.Title);
        });
        return problems;
    }

    // ------------------------------------------------------------- Engpaesse

    private void shortages(string surface, List<Problem> outp) {
        JobPayload? asm = view.Get("assemblers", surface);
        if(asm == null) return;

        int totalMachines = 0, totalStarving = 0;
        foreach(JsonProperty g in Json.Object(asm.Data, "by_item")) {
            totalMachines += Json.Int(g.Value, "total");
            totalStarving += Json.Int(g.Value, "starving");
        }
        if(totalMachines == 0) return;

        List<RootCause> roots = RootCauseAnalyzer.ComputeRootCauses(asm.Data);
        int emitted = 0;
        foreach(RootCause r in roots) {
            if(r.Machines <= 0) continue;
            // Auf einer Py-Basis stehen leicht 40 Wurzeln in der Liste. Die
            // Rangfolge steht schon, alles darunter ist Rauschen — und die
            // Liste geht per SignalR auch ins Dashboard.
            if(++emitted > MaxPerDomain) break;
            // Gemessen wird am Anteil der HUNGERNDEN Maschinen, nicht an allen:
            // auf einer grossen Basis sind 40 stehende Maschinen ein Prozent des
            // Bestands, aber womoeglich der halbe aktuelle Aerger. Am Gesamtbestand
            // gemessen landete jeder Engpass am Ende der Liste — genau unter dem,
            // was man eigentlich reparieren muesste.
            double share = r.Machines / (double)Math.Max(1, totalStarving);
            double sev = clamp(0.3 + 0.5 * share, 0.3, 0.9);
            string ownStatus = r.Produced ? topStatus(r.OwnStatus) : "здесь не производится";
            outp.Add(new Problem {
                Domain = "shortage",
                Severity = sev,
                Surface = surface,
                Title = $"Не хватает: {r.Item}",
                Detail = $"Зависит {r.Machines} простаивающих авт. в {r.BlockedItems.Count} группах "
                    + $"(дефицит {r.Amount:0.#}); статус источника: {ownStatus}",
                Suggestion = r.Produced
                    ? $"Увеличьте производство {r.Item} или проверьте подачу"
                    : $"{r.Item} не производится на {surface} — нужен импорт или собственное производство",
                Items = new List<string>(r.BlockedItems)
            });
        }
    }

    private void stalls(List<Problem> outp) {
        JobPayload? stall = view.Get("stall");
        if(stall == null) return;
        foreach(JsonElement s in Json.Array(stall.Data, "stalled")) {
            int seconds = Json.Int(s, "since_seconds");
            string item = Json.Str(s, "item");
            outp.Add(new Problem {
                Domain = "machines",
                Severity = clamp(seconds / (double)Math.Max(1, options.StallSecondsWarn) * 0.6, 0.2, 1),
                Title = $"{item}: простой производства",
                Detail = $"нет выпуска уже {seconds}с, причина: {Json.Str(s, "reason")}, "
                    + $"затронуто автоматов: {Json.Int(s, "machines_affected")}",
                Suggestion = "Проверьте подачу сырья или электропитание на этом участке",
                Items = new List<string> { item }
            });
        }
    }

    // ----------------------------------------------------------------- Strom

    private void power(string surface, List<Problem> outp) {
        JobPayload? p = view.Get("power", surface);
        if(p == null) return;

        foreach(JsonElement net in Json.Array(p.Data, "networks")) {
            int id = Json.Int(net, "id");
            double satisfaction = Json.Num(net, "satisfaction", 1);
            double consumption = Json.Num(net, "consumption");
            // Ein Netz ohne Verbrauch ist nicht unterversorgt, sondern leer.
            if(consumption > 0 && satisfaction < options.PowerSatisfactionWarn) {
                outp.Add(new Problem {
                    Domain = "power",
                    Severity = clamp(1 - satisfaction, 0.3, 1),
                    Surface = surface,
                    Title = $"Сеть {id}: нехватка энергии ({satisfaction * 100:0}%)",
                    Detail = $"Потребление {mw(consumption)} МВт, генерация {mw(Json.Num(net, "production"))} МВт, "
                        + $"макс. мощность {mw(Json.Num(net, "capacity"))} МВт",
                    Suggestion = "Увеличьте генерацию или отключите часть потребителей"
                });
            }

            JsonElement acc = Json.Sub(net, "accumulators");
            if(acc.ValueKind != JsonValueKind.Object) continue;
            double capacity = Json.Num(acc, "capacity");
            if(capacity <= 0) continue;
            double charge = Json.Num(acc, "energy") / capacity;
            double discharge = Json.Num(acc, "discharge_rate");
            double charging = Json.Num(acc, "charge_rate");
            // Fallende Ladung ist der Fruehindikator: die Satisfaction kann noch
            // 1.0 sein, waehrend die Akkus seit Stunden leerer werden.
            if(charge < 0.5 && discharge > charging) {
                outp.Add(new Problem {
                    Domain = "power",
                    Severity = clamp(0.9 - charge, 0.2, 0.9),
                    Surface = surface,
                    Title = $"Сеть {id}: аккумуляторы разряжаются ({charge * 100:0}%)",
                    Detail = $"Разряд {mw(discharge)} МВт против заряда {mw(charging)} МВт у "
                        + $"{Json.Int(acc, "count")} аккум.",
                    Suggestion = "Нарастите базовую генерацию — аккумуляторы уже не справляются"
                });
            }
        }
    }

    // ------------------------------------------------------------ Ressourcen

    private void resources(string surface, List<Problem> outp) {
        JobPayload? res = view.Get("resources", surface);
        if(res == null) return;

        List<Problem> idle = new List<Problem>();
        List<(Problem P, double Lost)> ranked = new List<(Problem, double)>();

        foreach(JsonProperty r in Json.Object(res.Data, "resources")) {
            double? depletion = Json.NumOrNull(r.Value, "depletion_seconds");
            if(depletion is double d && d > 0 && d < 12 * 3600) {
                outp.Add(new Problem {
                    Domain = "resources",
                    Severity = clamp(1 - d / (12 * 3600), 0.2, 0.95),
                    Surface = surface,
                    Title = $"{r.Name}: месторождение истощается",
                    Detail = $"осталось ~{d / 3600:0.#} ч при добыче {Json.Num(r.Value, "rate_current"):0}/мин",
                    Suggestion = "Освойте новое месторождение до остановки производства",
                    Items = new List<string> { r.Name }
                });
            }

            JsonElement drills = Json.Sub(r.Value, "drills");
            int total = Json.Int(drills, "total");
            int working = Json.Int(drills, "working");
            double rateMax = Json.Num(r.Value, "rate_max");
            double rateNow = Json.Num(r.Value, "rate_current");
            if(total < 5 || rateMax <= 0 || working >= total * 0.5) continue;

            // Stehende Bohrer sind fuer sich genommen kein Fehler: ein voller
            // Erzpuffer haelt sie voellig zu Recht an. Deshalb nur ein Hinweis
            // mittlerer Schwere — ob das Erz downstream wirklich gebraucht wird,
            // laesst sich ohne Pufferstaende (Mod 0.2.0) nicht sagen.
            ranked.Add((new Problem {
                Domain = "resources",
                Severity = clamp(0.25 + 0.35 * (1 - working / (double)total), 0.25, 0.6),
                Surface = surface,
                Title = $"{r.Name}: простаивает {total - working} из {total} буров",
                Detail = $"Добыча {rateNow:0}/мин из возможных {rateMax:0}/мин",
                Suggestion = "Проверьте вывоз руды или питание — либо потребителям сейчас не нужна руда",
                Items = new List<string> { r.Name }
            }, rateMax - rateNow));
        }

        // Nur die drei groessten Ausfaelle: sonst besteht die halbe Rangliste aus
        // Erzen, die gerade schlicht niemand abnimmt.
        ranked.Sort((a, b) => b.Lost.CompareTo(a.Lost));
        foreach((Problem p, double _) in ranked.Take(3)) idle.Add(p);
        outp.AddRange(idle);
    }

    // -------------------------------------------------------------- Roboter

    private void robots(string surface, List<Problem> outp) {
        JobPayload? log = view.Get("logistics", surface);
        if(log == null) return;

        foreach(JsonElement net in Json.Array(log.Data, "networks")) {
            JsonElement bots = Json.Sub(net, "logistic_robots");
            int total = Json.Int(bots, "total");
            int waiting = Json.Int(bots, "waiting_for_charge");
            if(total < 20 || waiting <= total * 0.1) continue;
            outp.Add(new Problem {
                Domain = "logistics",
                Severity = clamp(waiting / (double)total, 0.15, 0.7),
                Surface = surface,
                Title = $"Сеть {Json.Int(net, "id")}: {waiting} дронов ждут зарядки",
                Detail = $"{waiting} из {total} транспортных дронов в очереди, "
                    + $"дронстанций в сети: {Json.Int(net, "roboports")}",
                Suggestion = "Поставьте больше дронстанций на маршруте вместо добавления дронов"
            });
        }
    }

    // ---------------------------------------------------------------- Fluide

    /// <summary>
    /// Volle Tanks bei laufender Produktion sind auf Pyanodons der haeufigste
    /// versteckte Engpass: die Anlage steht nicht wegen fehlender Zutaten,
    /// sondern weil ein Nebenprodukt nicht abfliesst.
    /// </summary>
    private void fluids(string surface, List<Problem> outp) {
        JobPayload? fl = view.Get("fluids", surface);
        JobPayload? prod = view.Get("production", surface);
        if(fl == null) return;

        Dictionary<string, (double P, double C)> flows = new Dictionary<string, (double, double)>(StringComparer.Ordinal);
        if(prod != null) {
            foreach(JsonElement it in Json.Array(prod.Data, "items")) {
                if(Json.Str(it, "type") == "fluid") {
                    flows[Json.Str(it, "item")] = (Json.Num(it, "produced_per_min"), Json.Num(it, "consumed_per_min"));
                }
            }
        }

        List<(Problem P, double Weight)> ranked = new List<(Problem, double)>();
        foreach(JsonProperty f in Json.Object(fl.Data, "fluids")) {
            double fill = Json.Num(f.Value, "fill");
            int tanks = Json.Int(f.Value, "tanks");
            if(tanks < 2) continue;
            flows.TryGetValue(f.Name, out (double P, double C) flow);

            if(fill >= BufferClassifier.FullAt && flow.P > 0) {
                ranked.Add((new Problem {
                    Domain = "fluids",
                    Severity = clamp(0.35 + 0.3 * fill, 0.35, 0.7),
                    Surface = surface,
                    Title = $"{f.Name}: баки заполнены на {fill * 100:0}%",
                    Detail = $"Баков: {tanks}, приток {flow.P:0}/мин против расхода {flow.C:0}/мин",
                    Suggestion = "Не хватает потребителей — увеличьте расход или утилизацию. "
                        + "Иначе производство выше по линии встанет",
                    Items = new List<string> { f.Name }
                }, flow.P));
            } else if(fill <= BufferClassifier.EmptyAt && flow.C > 0) {
                ranked.Add((new Problem {
                    Domain = "fluids",
                    Severity = clamp(0.3 + flow.C / Math.Max(1, flow.P + flow.C) * 0.4, 0.3, 0.7),
                    Surface = surface,
                    Title = $"{f.Name}: баки пусты",
                    Detail = $"Баков: {tanks}, приток {flow.P:0}/мин против расхода {flow.C:0}/мин",
                    Suggestion = "Не хватает производства — ищите узкое место выше по линии",
                    Items = new List<string> { f.Name }
                }, flow.C));
            }
        }

        ranked.Sort((a, b) => b.Weight.CompareTo(a.Weight));
        foreach((Problem p, double _) in ranked.Take(5)) outp.Add(p);
    }

    // ------------------------------------------------------------- Bahnhoefe

    /// <summary>
    /// Bahnhoefe melden nur dann etwas, wenn ein Zug wirklich darauf wartet.
    ///
    /// Ein Bahnhof ohne Zug ist normal (Reserve, Ausbau, gerade abgefahren),
    /// und "am Zuglimit" ist auf einer eingestellten Basis der Regelfall — beide
    /// allein gemeldet ergaben auf dem Testsave 286 von 297 Stationen, also
    /// keine Aussage. Erst der Abgleich mit den Zuegen im Zustand
    /// destination_full zeigt, wo es wirklich staut.
    /// </summary>
    private void stations(string surface, List<Problem> outp) {
        JobPayload? st = view.Get("stations", surface);
        if(st == null) return;

        // Ziele der wartenden Zuege zaehlen.
        Dictionary<string, (int Waiting, int MaxStuck)> waiting =
            new Dictionary<string, (int, int)>(StringComparer.Ordinal);
        JobPayload? trains = view.Get("trains_derived");
        if(trains != null) {
            foreach(JsonElement p in Json.Array(trains.Data, "problems")) {
                if(Json.Str(p, "state") != "destination_full") continue;
                string dest = Json.Str(p, "schedule_station");
                if(dest.Length == 0) continue;
                waiting.TryGetValue(dest, out (int Waiting, int MaxStuck) w);
                waiting[dest] = (w.Waiting + 1, Math.Max(w.MaxStuck, Json.Int(p, "stuck_seconds")));
            }
        }
        if(waiting.Count == 0) return;

        List<(Problem P, int Weight)> ranked = new List<(Problem, int)>();
        foreach(JsonProperty s in Json.Object(st.Data, "stations")) {
            if(!waiting.TryGetValue(s.Name, out (int Waiting, int MaxStuck) w)) continue;
            int cnt = Json.Int(s.Value, "trains");
            double? limit = Json.NumOrNull(s.Value, "limit");
            ranked.Add((new Problem {
                Domain = "trains",
                Severity = clamp(0.3 + w.MaxStuck / 900.0, 0.3, 0.8),
                Surface = surface,
                Title = $"{s.Name}: {w.Waiting} {(w.Waiting == 1 ? "поезд ждёт" : "поездов ждут")} въезда",
                Detail = $"Остановок: {Json.Int(s.Value, "stops")}, назначено поездов: {cnt}"
                    + (limit is double l ? $"/{l:0}" : "") + $", "
                    + $"макс. ожидание {w.MaxStuck}с",
                // Zuglimit 0 ist kein Ueberlauf, sondern eine abgeschaltete
                // Station — meist eine Schaltbedingung, die nicht mehr greift.
                // Das sieht in der Zahl genauso aus und ist ein ganz anderer Fehler.
                Suggestion = limit is double lim && lim == 0
                    ? "Лимит поездов равен 0 — станция отключена. Проверьте логическое условие"
                    : "Узкое место в разгрузке на станции — ускорьте выгрузку, а не число поездов"
            }, w.Waiting * 1000 + w.MaxStuck));
        }

        ranked.Sort((a, b) => b.Weight.CompareTo(a.Weight));
        foreach((Problem p, int _) in ranked.Take(5)) outp.Add(p);
    }

    // ---------------------------------------------------------------- Alerts

    private void alerts(List<Problem> outp) {
        JobPayload? a = view.Get("alerts");
        if(a == null) return;

        foreach(KeyValuePair<string, double> kv in Json.NumMap(a.Data, "by_type")) {
            if(kv.Value <= 0) continue;
            outp.Add(new Problem {
                Domain = "alerts",
                Severity = kv.Key == "entity_destroyed" ? 0.8 : 0.45,
                Title = $"Игровое оповещение: {kv.Key} ({kv.Value:0})",
                Detail = "из списка оповещений подключённых игроков",
                Suggestion = "Проверьте отмеченное место в игре"
            });
        }

        // Zerstoerte Gebaeude zaehlt der Mod selbst — auf einem Headless-Server
        // ohne verbundenen Spieler ist die Alert-Liste oben immer leer.
        int destroyed = Json.Int(a.Data, "destroyed_total");
        if(destroyed > 0) {
            List<string> what = new List<string>();
            foreach(JsonElement d in Json.Array(a.Data, "destroyed_by_name")) {
                what.Add($"{Json.Str(d, "name")}×{Json.Int(d, "count")}");
            }
            outp.Add(new Problem {
                Domain = "alerts",
                Severity = 0.75,
                Title = $"Уничтожено построек: {destroyed}",
                Detail = what.Count > 0 ? string.Join(", ", what.Take(6)) : "с начала игры",
                Suggestion = "Проверьте оборону — счётчик ведётся с начала партии"
            });
        }
    }

    // ----------------------------------------------------------------- Zuege

    private void trains(List<Problem> outp) {
        JobPayload? t = view.Get("trains_derived");
        if(t == null) return;

        // Nach Zustand gruppieren: "12 Zuege ohne Weg" ist eine Meldung, nicht zwoelf.
        Dictionary<string, (int Count, int MaxStuck, List<string> Stations)> byState =
            new Dictionary<string, (int, int, List<string>)>(StringComparer.Ordinal);
        foreach(JsonElement p in Json.Array(t.Data, "problems")) {
            string state = Json.Str(p, "state");
            if(!byState.TryGetValue(state, out (int Count, int MaxStuck, List<string> Stations) g)) {
                g = (0, 0, new List<string>());
            }
            g.Count++;
            g.MaxStuck = Math.Max(g.MaxStuck, Json.Int(p, "stuck_seconds"));
            string station = Json.Str(p, "schedule_station");
            if(station.Length > 0 && !g.Stations.Contains(station)) g.Stations.Add(station);
            byState[state] = g;
        }

        foreach(KeyValuePair<string, (int Count, int MaxStuck, List<string> Stations)> kv in byState) {
            bool hard = kv.Key == "no_path" || kv.Key == "no_schedule" || kv.Key == "path_lost";
            double sev = hard ? 0.85 : clamp(kv.Value.MaxStuck / 600.0, 0.15, 0.7);
            outp.Add(new Problem {
                Domain = "trains",
                Severity = sev,
                Title = $"{kv.Value.Count} {(kv.Value.Count == 1 ? "поезд" : "поездов")}: {kv.Key}",
                Detail = $"макс. простой {kv.Value.MaxStuck}с"
                    + (kv.Value.Stations.Count > 0
                        ? $", станции: {string.Join(", ", kv.Value.Stations.Take(5))}" : ""),
                Suggestion = hard
                    ? "Путь или расписание сломаны — само это не исправится"
                    : "Станция назначения перегружена: проверьте разгрузку или лимит поездов"
            });
        }
    }

    // ----------------------------------------------------------- Plattformen

    private void platforms(List<Problem> outp) {
        JobPayload? pl = view.Get("platforms");
        if(pl == null) return;
        foreach(JsonElement p in Json.Array(pl.Data, "platforms")) {
            List<string> warnings = Json.StrList(p, "warnings");
            if(warnings.Count == 0) continue;
            outp.Add(new Problem {
                Domain = "platforms",
                Severity = 0.5,
                Title = $"Платформа {Json.Str(p, "name")}: {string.Join(", ", warnings)}",
                Detail = $"Состояние: {Json.Str(p, "state")}, позиция: {Json.Str(p, "location")}",
                Suggestion = "Проверьте запас топлива на платформе"
            });
        }
    }

    // ------------------------------------------------------------ Forschung

    private void research(List<Problem> outp) {
        JobPayload? rs = view.Get("research_state", view.PrimarySurface);
        if(rs == null) return;

        int queue = Json.Int(rs.Data, "queue_len");
        int candidates = 0;
        foreach(JsonElement _ in Json.Array(rs.Data, "candidates")) candidates++;
        if(queue == 0 && candidates > 0) {
            outp.Add(new Problem {
                Domain = "research",
                Severity = 0.4,
                Title = "Нет активного исследования",
                Detail = $"Доступно технологий: {candidates}, очередь исследований пуста",
                Suggestion = "Запустите исследование — иначе лаборатории простаивают"
            });
        }

        int labs = Json.Int(rs.Data, "active_labs");
        if(queue > 0 && labs == 0) {
            outp.Add(new Problem {
                Domain = "research",
                Severity = 0.5,
                Title = "Исследование выбрано, но лаборатории не работают",
                Detail = "активных лабораторий: 0",
                Suggestion = "Не хватает исследовательских пакетов или электропитания в лабораториях"
            });
        }
    }

    // ----------------------------------------------------------------- Hilfen

    private static double clamp(double v, double min, double max) => Math.Min(max, Math.Max(min, v));

    private static double mw(double watt) => Math.Round(watt / 1_000_000, 1);

    /// <summary>Haeufigster Status eines Histogramms — die kurze Begruendung.</summary>
    private static string topStatus(Dictionary<string, int> status) {
        string best = "неизвестно";
        int max = -1;
        foreach(KeyValuePair<string, int> kv in status) {
            if(kv.Value > max) { max = kv.Value; best = kv.Key; }
        }
        return max <= 0 ? "неизвестно" : $"{best} ({max})";
    }
}
