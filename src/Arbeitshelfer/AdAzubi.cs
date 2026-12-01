using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Arbeitshelfer;

public sealed record AbteilungsKonto(string Sam, string Name, bool Aktiv, bool Gesperrt, DateTime? Ablauf, string? Beschreibung)
{
    public string Anzeige =>
        $"{Sam}{(Aktiv ? "" : "  (deaktiviert)")}{(Gesperrt ? "  (gesperrt)" : "")}" +
        (Ablauf is DateTime a ? $"  – bis {a:dd.MM.yyyy HH:mm}" : "  – kein Ablaufdatum");
}

public sealed record AdPerson(string Sam, string Name, string? Mail, string? Vorname)
{
    public string Anzeige => Mail is null ? $"{Name} ({Sam}) – keine Mailadresse" : $"{Name} ({Mail})";
}

/// <summary>Ergebnis der drei AD-Schritte. Die Schritte sind nicht atomar – Teilzustände sind möglich.</summary>
public sealed record AzubiErgebnis(bool Kennwort, bool Anmeldung, bool Ablauf, IReadOnlyList<string> Fehler)
{
    public bool Vollstaendig => Kennwort && Anmeldung && Ablauf;
}

public sealed class AdFehler(string meldung) : Exception(meldung);

/// <summary>
/// Abteilungskonten für Azubis/Praktikanten im AD bearbeiten (PowerShell-Modul ActiveDirectory / RSAT).
/// Alle Abfragen und Änderungen laufen gegen denselben, festen Domänencontroller.
/// Das neue Kennwort wird über die Standardeingabe übergeben – nie über die Kommandozeile –,
/// damit es weder in der Prozessliste noch im Skriptblock-Protokoll oder einem Transkript landet.
/// </summary>
public static partial class AdAzubi
{
    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_]{0,253}$")]
    private static partial Regex HostRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_]{0,63}$")]
    private static partial Regex SamRegex();

    [GeneratedRegex(@"^[\p{L}0-9 .\-_]{2,40}$")]
    private static partial Regex SuchRegex();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9.\-_]{0,63}\*?$")]
    private static partial Regex MusterRegex();

    // ── Kennwort ──

    private const string Gross = "ABCDEFGHJKLMNPQRSTUVWXYZ";   // ohne I, O
    private const string Klein = "abcdefghijkmnopqrstuvwxyz";  // ohne l
    private const string Ziffern = "23456789";                 // ohne 0, 1
    private const string Sonder = "!#$%&*+-=?@_";              // keine Tottasten (^ ´ ` ~), keine Anführungszeichen

    /// <summary>Kryptografisch sicheres Kennwort mit mindestens je einem Zeichen jeder Klasse.</summary>
    public static string KennwortErzeugen(int laenge = 24)
    {
        if (laenge < 12) throw new ArgumentOutOfRangeException(nameof(laenge), "Mindestens 12 Zeichen.");
        var alle = Gross + Klein + Ziffern + Sonder;
        var zeichen = new char[laenge];
        zeichen[0] = Gross[RandomNumberGenerator.GetInt32(Gross.Length)];
        zeichen[1] = Klein[RandomNumberGenerator.GetInt32(Klein.Length)];
        zeichen[2] = Ziffern[RandomNumberGenerator.GetInt32(Ziffern.Length)];
        zeichen[3] = Sonder[RandomNumberGenerator.GetInt32(Sonder.Length)];
        for (var i = 4; i < laenge; i++) zeichen[i] = alle[RandomNumberGenerator.GetInt32(alle.Length)];
        for (var i = laenge - 1; i > 0; i--) // Fisher-Yates mit sicherem Zufall
        {
            var j = RandomNumberGenerator.GetInt32(i + 1);
            (zeichen[i], zeichen[j]) = (zeichen[j], zeichen[i]);
        }
        return new string(zeichen);
    }

    // ── AD-Abfragen ──

    /// <summary>Einen Domänencontroller ermitteln (wird dann für alles Weitere festgehalten).</summary>
    public static async Task<string> DomaenencontrollerFindenAsync()
    {
        var aus = await PowerShellAsync("""
            $dc = Get-ADDomainController -Discover -ErrorAction Stop
            [Console]::Out.Write(@($dc.HostName)[0])
            """);
        var dc = aus.Trim();
        if (!HostRegex().IsMatch(dc)) throw new AdFehler("Kein Domänencontroller gefunden.");
        return dc;
    }

    public static async Task<List<AbteilungsKonto>> KontenLadenAsync(string dc, IEnumerable<string> muster)
    {
        PruefeHost(dc);
        var teile = muster.Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
        if (teile.Count == 0 || teile.Any(m => !MusterRegex().IsMatch(m)))
            throw new AdFehler("Ungültiges Kontomuster (erlaubt z. B. azubi*;praktikant*).");
        var filter = string.Join(" -or ", teile.Select(m => $"SamAccountName -like '{(m.EndsWith('*') ? m : m + "*")}'"));

        var json = await PowerShellAsync($$"""
            $liste = Get-ADUser -Server '{{dc}}' -Filter "{{filter}}" -Properties AccountExpirationDate,Enabled,LockedOut,Description |
                Sort-Object SamAccountName | ForEach-Object {
                    [pscustomobject]@{
                        Sam = $_.SamAccountName; Name = $_.Name; Aktiv = [bool]$_.Enabled; Gesperrt = [bool]$_.LockedOut
                        Ablauf = $(if ($_.AccountExpirationDate) { $_.AccountExpirationDate.ToString('yyyy-MM-ddTHH:mm:ss') } else { $null })
                        Beschreibung = $_.Description
                    }
                }
            [Console]::Out.Write((ConvertTo-Json -InputObject @($liste) -Compress))
            """);

        var konten = new List<AbteilungsKonto>();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        foreach (var e in doc.RootElement.EnumerateArray())
        {
            DateTime? ablauf = e.TryGetProperty("Ablauf", out var a) && a.ValueKind == JsonValueKind.String
                ? DateTime.ParseExact(a.GetString()!, "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)
                : null;
            konten.Add(new AbteilungsKonto(
                Text(e, "Sam") ?? "", Text(e, "Name") ?? "",
                e.GetProperty("Aktiv").GetBoolean(), e.GetProperty("Gesperrt").GetBoolean(),
                ablauf, Text(e, "Beschreibung")));
        }
        return konten;
    }

    public static async Task<List<AdPerson>> PersonenSuchenAsync(string dc, string suche)
    {
        PruefeHost(dc);
        suche = suche.Trim();
        if (!SuchRegex().IsMatch(suche)) throw new AdFehler("Suchbegriff: 2–40 Buchstaben, Ziffern, Leerzeichen, Punkt oder Bindestrich.");

        var json = await PowerShellAsync($$"""
            $q = '{{suche}}'
            $liste = Get-ADUser -Server '{{dc}}' -ResultSetSize 25 -Properties mail,GivenName `
                -Filter "Enabled -eq 'True' -and (Name -like '*$q*' -or SamAccountName -like '*$q*' -or mail -like '*$q*')" |
                Sort-Object Name | ForEach-Object {
                    [pscustomobject]@{ Sam = $_.SamAccountName; Name = $_.Name; Mail = $_.mail; Vorname = $_.GivenName }
                }
            [Console]::Out.Write((ConvertTo-Json -InputObject @($liste) -Compress))
            """);

        var personen = new List<AdPerson>();
        using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "[]" : json);
        foreach (var e in doc.RootElement.EnumerateArray())
            personen.Add(new AdPerson(Text(e, "Sam") ?? "", Text(e, "Name") ?? "", Text(e, "Mail"), Text(e, "Vorname")));
        return personen;
    }

    // ── Änderung ──

    /// <summary>
    /// Kennwort zurücksetzen, „Kennwort bei nächster Anmeldung ändern“ aus, Kontoablauf setzen.
    /// Jeder Schritt wird einzeln versucht und gemeldet.
    /// </summary>
    public static async Task<AzubiErgebnis> AusfuehrenAsync(string dc, string sam, string kennwort, DateTime ablauf)
    {
        PruefeHost(dc);
        if (!SamRegex().IsMatch(sam)) throw new AdFehler("Ungültiger Kontoname.");
        var ablaufText = ablauf.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);

        var json = await PowerShellAsync($$"""
            $ErrorActionPreference = 'Stop'
            $kw = [Console]::In.ReadLine()
            $sicher = ConvertTo-SecureString -String $kw -AsPlainText -Force
            $kw = $null
            $ablauf = [datetime]::ParseExact('{{ablaufText}}', 'yyyy-MM-ddTHH:mm:ss', [Globalization.CultureInfo]::InvariantCulture)
            $r = [ordered]@{ Kennwort = $false; Anmeldung = $false; Ablauf = $false; Fehler = @() }
            try { Set-ADAccountPassword -Server '{{dc}}' -Identity '{{sam}}' -Reset -NewPassword $sicher; $r.Kennwort = $true }
            catch { $r.Fehler += "Kennwort: $($_.Exception.Message)" }
            try { Set-ADUser -Server '{{dc}}' -Identity '{{sam}}' -ChangePasswordAtLogon $false; $r.Anmeldung = $true }
            catch { $r.Fehler += "Anmeldung: $($_.Exception.Message)" }
            try { Set-ADAccountExpiration -Server '{{dc}}' -Identity '{{sam}}' -DateTime $ablauf; $r.Ablauf = $true }
            catch { $r.Fehler += "Ablauf: $($_.Exception.Message)" }
            [Console]::Out.Write((ConvertTo-Json -InputObject ([pscustomobject]$r) -Compress))
            """, stdin: kennwort);

        using var doc = JsonDocument.Parse(json);
        var w = doc.RootElement;
        var fehler = w.TryGetProperty("Fehler", out var f)
            ? (f.ValueKind == JsonValueKind.Array ? f.EnumerateArray().Select(x => x.GetString() ?? "").ToList()
                : f.ValueKind == JsonValueKind.String ? new List<string> { f.GetString()! } : new List<string>())
            : new List<string>();
        return new AzubiErgebnis(w.GetProperty("Kennwort").GetBoolean(), w.GetProperty("Anmeldung").GetBoolean(),
            w.GetProperty("Ablauf").GetBoolean(), fehler);
    }

    // ── Hilfen ──

    private static void PruefeHost(string dc)
    {
        if (!HostRegex().IsMatch(dc)) throw new AdFehler("Ungültiger Domänencontroller-Name.");
    }

    private static string? Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static async Task<string> PowerShellAsync(string skript, string? stdin = null)
    {
        var voll = """
            $ErrorActionPreference = 'Stop'
            [Console]::OutputEncoding = [System.Text.Encoding]::UTF8
            try { Import-Module ActiveDirectory -ErrorAction Stop } catch { [Console]::Error.Write('MODUL'); exit 2 }
            try {
            """ + "\n" + skript + "\n" + """
            } catch { [Console]::Error.Write($_.Exception.Message); exit 1 }
            """;

        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var a in new[] { "-NoProfile", "-NonInteractive", "-ExecutionPolicy", "Bypass", "-EncodedCommand",
                     Convert.ToBase64String(Encoding.Unicode.GetBytes(voll)) })
            psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new AdFehler("PowerShell konnte nicht gestartet werden.");
        if (stdin is not null) await p.StandardInput.WriteLineAsync(stdin);
        p.StandardInput.Close();

        using var zeitlimit = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var aus = p.StandardOutput.ReadToEndAsync(zeitlimit.Token);
        var err = p.StandardError.ReadToEndAsync(zeitlimit.Token);
        try
        {
            await p.WaitForExitAsync(zeitlimit.Token);
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch { /* egal */ }
            throw new AdFehler("Zeitüberschreitung bei der AD-Abfrage.");
        }

        var stdout = await aus;
        var stderr = (await err).Trim();
        return p.ExitCode switch
        {
            0 => stdout,
            2 => throw new AdFehler("PowerShell-Modul „ActiveDirectory“ (RSAT) nicht gefunden."),
            _ => throw new AdFehler(string.IsNullOrEmpty(stderr) ? "AD-Befehl fehlgeschlagen." : stderr.Split('\n')[0].Trim()),
        };
    }
}
