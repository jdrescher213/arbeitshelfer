using System.Diagnostics;

namespace Arbeitshelfer;

/// <summary>Erstellt eine E-Mail als Entwurf. Gesendet wird nie automatisch.</summary>
public static class Mail
{
    /// <summary>
    /// Öffnet einen Outlook-Entwurf (Outlook muss installiert sein).
    /// Gibt false zurück, wenn Outlook nicht verfügbar ist.
    /// </summary>
    public static bool OutlookEntwurf(string an, string betreff, string text)
    {
        var typ = Type.GetTypeFromProgID("Outlook.Application");
        if (typ is null) return false;
        dynamic? outlook = null;
        dynamic? mail = null;
        try
        {
            outlook = Activator.CreateInstance(typ);
            if (outlook is null) return false;
            mail = outlook.CreateItem(0); // olMailItem
            mail.To = an;
            mail.Subject = betreff;
            mail.Body = text;
            mail.Display(false); // nur anzeigen – Senden macht der Benutzer
            return true;
        }
        finally
        {
            if (mail is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(mail);
            if (outlook is not null) System.Runtime.InteropServices.Marshal.FinalReleaseComObject(outlook);
        }
    }

    /// <summary>Ersatz ohne Outlook: Standard-Mailprogramm öffnen (ohne Kennwort im Text).</summary>
    public static void MailtoOeffnen(string an, string betreff, string text)
    {
        var url = $"mailto:{Uri.EscapeDataString(an)}?subject={Uri.EscapeDataString(betreff)}&body={Uri.EscapeDataString(text)}";
        Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
    }

    public static string Fuellen(string vorlage, string name, string konto, string kennwort, DateTime ablauf) =>
        vorlage.Replace("{Name}", name)
               .Replace("{Konto}", konto)
               .Replace("{Kennwort}", kennwort)
               .Replace("{Ablauf}", ablauf.ToString("dd.MM.yyyy HH:mm"));
}
