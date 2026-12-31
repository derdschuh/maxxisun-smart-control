namespace SmartControl;

/// <summary>Eine Viertelstunde der Planung. Energien in kWh, Preis in ct/kWh. <paramref name="Share"/>: Dauer in Stunden, für die laufende nur der Rest.</summary>
public sealed record NeedHour(DateTime Hour, double Price, double Load, double Sun, double Share = 0.25);

/// <summary>Speicher aller CCUs zusammen, in kWh und kW.</summary>
public sealed record NeedBattery(double Capacity, double Stored, double Min, double Max, double ChargeKw, double OutputKw);

/// <summary>Was der Nutzer für Verluste und Abnutzung ansetzt. <paramref name="Spread"/>: selbst gewählter Preisabstand in ct/kWh; null = aus Verlusten und Abnutzung berechnen.</summary>
public sealed record NeedCosts(double LossPercent = NeedCosts.DefaultLoss, double WearCent = NeedCosts.DefaultWear, double? Spread = null)
{
    /// <summary>Netz → Speicher → Haus, Messung einer CCU V2+ durch raspberry.tips: 21 bis 30 % Verlust.</summary>
    public const double DefaultLoss = 26, DefaultWear = 2;
    /// <summary>Wirkungsgrad je Richtung.</summary>
    public double Eff => Math.Sqrt(1 - Math.Clamp(LossPercent, 0, 90) / 100);
    /// <summary>Was eine kWh aus dem Speicher wirklich kostet, die für <paramref name="price"/> gekauft wurde.</summary>
    public double RealCost(double price) => price / (Eff * Eff) + WearCent;
    /// <summary>Ab diesem Preis wird der Speicher genutzt: eigener Abstand oder berechnet.</summary>
    public double UseFrom(double price) => Spread is double s ? price + s : RealCost(price);
}

/// <param name="Hours">Laden aus dem Netz</param>
/// <param name="Holds">Speicher für teurere Stunden aufheben</param>
/// <param name="SavedCent">Ersparnis gegenüber dem Betrieb ohne Plan, mit Verlusten und Abnutzung; negativ = kostet mehr</param>
public sealed record NeedPlan(HashSet<DateTime> Hours, HashSet<DateTime> Holds, double GridKwh, double SavedCent);

/// <summary>Auswahl nach Preisgrenzen für einen Tag oder die kommenden 24 Stunden.</summary>
public sealed record PriceLines(HashSet<DateTime> Hours, HashSet<DateTime> Holds, double Buy, double Use);

/// <summary>
/// Sucht die Stunden, in denen aus dem Netz geladen oder der Speicher geschont wird. Berücksichtigt Verbrauch, Sonne, Ladestand und Verluste.
/// Außerhalb dieser Zeiten verhält sich der Speicher wie im Automatikbetrieb: Überschuss laden, Verbrauch decken.
/// </summary>
public static class ChargeNeed
{
    private enum Act { Auto, Hold, Charge }
    private const int Steps = 400;
    /// <summary>So viel Cent muss eine einzelne Viertelstunde bringen, sonst bleibt sie auf „Automatisch“. Beim Laden reicht jeder echte Vorteil.</summary>
    private const double MinHoldGain = 0.12, MinChargeGain = 0.012;

    public static NeedPlan Plan(IReadOnlyList<NeedHour> hours, NeedBattery b, NeedCosts c, bool holds)
    {
        var none = new NeedPlan(new(), new(), 0, 0);
        if (hours.Count == 0 || b.Capacity <= 0 || b.ChargeKw <= 0 || b.Max <= b.Min) return none;
        double eff = c.Eff;

        // Rest im Speicher am Ende ist so viel wert wie der billigste Strom: Auf Vorrat laden lohnt sich damit nie
        double rest = Math.Max(0, hours.Min(h => h.Price)) * eff;
        double End(double e) => -Math.Max(0, e - b.Min) * eff * rest;

        // Rückwärts rechnen: niedrigste Kosten ab Stunde t bei Speicherinhalt e
        var cost = new double[hours.Count + 1][];
        cost[hours.Count] = Enumerable.Range(0, Steps + 1).Select(i => End(b.Capacity * i / Steps)).ToArray();
        for (int t = hours.Count - 1; t >= 0; t--)
        {
            cost[t] = new double[Steps + 1];
            for (int i = 0; i <= Steps; i++)
            {
                double e = b.Capacity * i / Steps, best = Math.Min(Total(t, e, Act.Auto), Total(t, e, Act.Charge));
                cost[t][i] = holds ? Math.Min(best, Total(t, e, Act.Hold)) : best;
            }
        }
        double At(double[] v, double e)
        {
            double x = Math.Clamp(e / b.Capacity, 0, 1) * Steps;
            int i = Math.Min((int)x, Steps - 1);
            return v[i] + (v[i + 1] - v[i]) * (x - i);
        }
        double Total(int t, double e, Act act)
        {
            var (next, import, loaded) = Step(hours[t], b, e, act, eff);
            double p = hours[t].Price;
            // Mit eigenem Preisabstand entscheidet der Nutzer: gekaufter Strom zählt mit Preis plus Abstand statt mit Verlusten und Abnutzung
            double pay = c.Spread is double s ? (import - loaded / eff) * p + loaded * eff * (p + s) : import * p + loaded * c.WearCent;
            return pay + At(cost[t + 1], next);
        }

        var picked = new HashSet<DateTime>();
        var held = new HashSet<DateTime>();
        double level = b.Stored, plain = b.Stored, paid = 0, paidPlain = 0, grid = 0;
        var modes = new char[hours.Count];
        for (int t = 0; t < hours.Count; t++)
        {
            double auto = Total(t, level, Act.Auto), charge = Total(t, level, Act.Charge), hold = holds ? Total(t, level, Act.Hold) : double.MaxValue;
            var act = charge < auto - MinChargeGain && charge <= hold ? Act.Charge : hold < auto - MinHoldGain ? Act.Hold : Act.Auto;
            var (next, _, loaded) = Step(hours[t], b, level, act, eff);
            if (act == Act.Charge && loaded < 0.005) act = holds ? Act.Hold : Act.Auto;   // schon voll: nur noch nicht entladen
            modes[t] = act switch { Act.Charge => 'C', Act.Hold => 'H', _ => 'A' };
            level = next;
        }
        Quarters.Smooth(modes);

        // Mit dem zusammengefassten Plan noch einmal rechnen, damit die Zahlen zu dem passen, was in die CCU kommt
        level = b.Stored;
        for (int t = 0; t < hours.Count; t++)
        {
            var act = modes[t] switch { 'C' => Act.Charge, 'H' => Act.Hold, _ => Act.Auto };
            var (next, import, loaded) = Step(hours[t], b, level, act, eff);
            if (act == Act.Charge) { picked.Add(hours[t].Hour); grid += loaded / eff; }
            if (act == Act.Hold) held.Add(hours[t].Hour);
            paid += import * hours[t].Price + loaded * c.WearCent;
            level = next;
            (plain, import, _) = Step(hours[t], b, plain, Act.Auto, eff);
            paidPlain += import * hours[t].Price;
        }
        double saved = paidPlain + End(plain) - paid - End(level);
        return picked.Count + held.Count == 0 ? none : new NeedPlan(picked, held, grid, saved);
    }

    /// <summary>Eine Viertelstunde simulieren: neuer Speicherinhalt, Netzbezug, davon in den Speicher geladen.</summary>
    private static (double Level, double Import, double Loaded) Step(NeedHour h, NeedBattery b, double e, Act act, double eff)
    {
        if (act != Act.Auto)
        {
            // Beim Laden und Halten gibt die CCU nichts ab: Sonne geht in den Speicher, das Haus läuft am Netz
            double withSun = Math.Max(e, Math.Min(b.Max, e + h.Sun));
            double add = act == Act.Charge ? Math.Clamp(b.Max - withSun, 0, b.ChargeKw * h.Share * eff) : 0;
            return (withSun + add, h.Load + add / eff, add);
        }
        double limit = b.OutputKw * h.Share;
        double direct = Math.Min(Math.Min(h.Load, h.Sun), limit);
        double fromBattery = Math.Min(Math.Min(h.Load - direct, limit - direct), Math.Max(0, e - b.Min) * eff);
        double level = Math.Max(e, Math.Min(b.Max, e + h.Sun - direct)) - fromBattery / eff;
        return (level, h.Load - direct - fromBattery, 0);
    }

    /// <summary>
    /// Das beste Paar aus Kaufen und späterem Verbrauchen: Einkaufspreis, damit nötiger Verkaufspreis und teuerste Stunde danach.
    /// Damit lässt sich erklären, warum nicht geladen wird.
    /// </summary>
    public static (NeedHour Buy, double Needed, NeedHour Peak)? BestPair(IReadOnlyList<NeedHour> hours, NeedCosts c)
    {
        (NeedHour, double, NeedHour)? best = null;
        double gain = double.MinValue;
        for (int i = 0; i < hours.Count; i++)
            for (int k = i + 1; k < hours.Count; k++)
                if (hours[k].Load > hours[k].Sun && hours[k].Price - c.UseFrom(hours[i].Price) is var g && g > gain)
                    (gain, best) = (g, (hours[i], c.UseFrom(hours[i].Price), hours[k]));
        return best;
    }

    /// <summary>Feste Ladedauer, <paramref name="count"/> in Viertelstunden: die günstigsten laden, bis zur Nutzungsgrenze halten, darüber den Speicher nutzen.</summary>
    public static PriceLines? Pick(IReadOnlyList<(DateTime Hour, double Price)> hours, int count, NeedCosts c, bool holds)
    {
        if (hours.Count == 0 || count <= 0) return null;
        var charge = hours.OrderBy(h => h.Price).ThenBy(h => h.Hour).Take(count).ToList();
        double buy = charge.Max(h => h.Price), use = c.UseFrom(buy);
        var set = charge.Select(h => h.Hour).ToHashSet();
        var row = hours.OrderBy(h => h.Hour).ToList();
        var modes = row.Select(h => set.Contains(h.Hour) ? 'C' : holds && h.Price < use ? 'H' : 'A').ToArray();
        Quarters.Smooth(modes);
        HashSet<DateTime> Of(char m) => row.Where((_, i) => modes[i] == m).Select(h => h.Hour).ToHashSet();
        return new(Of('C'), Of('H'), buy, use);
    }

    /// <summary>
    /// Durchschnittlicher Hausverbrauch je Uhrzeit in kWh aus den letzten 14 Tagen; null bei weniger als 3 Tagen.
    /// Stunden, in denen der Speicher offenbar aus dem Netz geladen hat, ohne dass die Menge bekannt ist, zählen nicht mit.
    /// </summary>
    public static double[]? LoadProfile(IEnumerable<HourSum> real, DateTime today, double capacityKwh = 0)
    {
        var all14 = real.Where(r => r.Hour >= today.AddDays(-14) && r.Sec >= 3000).OrderBy(r => r.Hour).ToList();
        if (all14.Select(r => r.Hour.Date).Distinct().Count() < 3) return null;
        var before = all14.ToDictionary(r => r.Hour, r => r.MeanSoc);
        bool Hidden(HourSum r) => capacityKwh > 0 && r.Charged < 50 && before.TryGetValue(r.Hour.AddHours(-1), out var soc) &&
            (r.MeanSoc - soc) / 100 * capacityKwh * 1000 > r.Pv + 300;
        var rows = all14.Where(r => !Hidden(r)).ToList();
        if (rows.Count == 0) return null;
        double all = rows.Average(r => r.House);
        return Enumerable.Range(0, 24).Select(h => rows.Where(r => r.Hour.Hour == h).Select(r => r.House).DefaultIfEmpty(all).Average() / 1000).ToArray();
    }
}
