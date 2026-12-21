using System.Security.Cryptography;
using System.Text;
using System.IO;
using Microsoft.Win32;

namespace EnshiVision.Licensing;

// Isolated test identity. No production key or customer license is needed.
internal static class IssuerPublicKey
{
    internal static string Value { get; set; }
}

internal static class Program
{
    private static void Require(bool condition, string test)
    {
        if (!condition) throw new Exception(test);
        Console.WriteLine("PASS " + test);
    }

    private static void Reject(Action test, string name)
    {
        try { test(); }
        catch (FormatException) { Console.WriteLine("PASS " + name); return; }
        throw new Exception(name);
    }

    [STAThread]
    public static void Main()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        IssuerPublicKey.Value = Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
        string Sign(string payload) => payload + "|" +
            Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(payload), HashAlgorithmName.SHA256));
        string machine = new('A', 32);
        var picker = new ValidityPicker();
        var now = DateTimeOffset.UtcNow;
        Require(picker.Term.SelectedIndex == 0, "default 1 day");
        int[] days = [1, 3, 7, 15, 30];
        for (int i = 0; i < days.Length; ++i)
        {
            picker.Term.SelectedIndex = i;
            var until = picker.Deadline(now);
            var token = Sign(LicenseFormat.Payload(machine, until, now));
            Require(LicenseFormat.Authenticate(token, machine).Issued == now, "signed issue time");
            Require(LicenseFormat.Verify(token, machine) - now == TimeSpan.FromHours(24 * days[i]),
                $"signed duration {24 * days[i]} hours");
            Reject(() => LicenseFormat.Verify(token, new string('B', 32)), "wrong machine");
            Reject(() => LicenseFormat.Verify(token.Replace(token.Split('|')[2], "permanent"), machine),
                "edited expiration");
        }
        picker.Term.SelectedIndex = 5;
        picker.Day.SelectedDate = DateTime.Today.AddDays(2);
        picker.Hour.SelectedIndex = 17;
        picker.Minute.SelectedIndex = 23;
        var custom = picker.Deadline(now);
        Require(LicenseFormat.Verify(Sign(LicenseFormat.Payload(machine, custom)), machine) ==
            new DateTimeOffset(DateTime.Today.AddDays(2).AddHours(17).AddMinutes(23)), "custom local 17:23");
        Reject(() => picker.Deadline(custom.Value), "reject cutoff equal to now");
        Reject(() => LicenseFormat.Payload(machine, now.AddSeconds(-1)), "past issue");
        var expired = Sign($"ES-Vision-Studio/v2|{machine}|{now.UtcDateTime:O}");
        Reject(() => LicenseFormat.Verify(expired, machine), "expired signed v2");
        picker.Term.SelectedIndex = 6;
        Require(LicenseFormat.Verify(Sign(LicenseFormat.Payload(machine, picker.Deadline(now))), machine)
            == null, "permanent");
        var legacy = $"ES-Vision-Studio/v1|{machine}|";
        Require(LicenseFormat.Verify(Sign(legacy + DateTime.Today.ToString("yyyy-MM-dd")), machine)
            == new DateTimeOffset(DateTime.Today.AddDays(1)), "legacy inclusive date");
        Reject(() => LicenseFormat.Verify(Sign(legacy + DateTime.Today.AddDays(-1).ToString("yyyy-MM-dd")),
            machine), "expired legacy");

        var grant = LicenseFormat.Authenticate(Sign(LicenseFormat.Payload(machine, now.AddDays(1), now)), machine);
        var previous = LicenseFormat.Authenticate(Sign($"ES-Vision-Studio/v2|{machine}|{now.AddDays(1).UtcDateTime:O}"), machine);
        foreach (var item in new[] { grant, previous })
        {
            var history = new ClockHistory();
            Require(history.Check(item, new(now, 50000), false, default) == null, "start");
            Require(history.Check(item, new(now.AddHours(2), 80000), false, default) == null, "progress");
            Require(history.Check(item, new(now.AddHours(1), 1000), false, default) != null &&
                history.Challenge != null, "rollback across reboot");
            Require(history.Check(item, new(now.AddHours(3), 2000), false, default) != null, "lock persists after clock correction");
            history = new ClockHistory();
            Require(history.Check(item, new(now.AddDays(1), 20000), false, default) != null &&
                history.Expired.Contains(item.Id), "expiry at exact deadline");
            Require(history.Check(item, new(now.AddDays(1).AddSeconds(-5), 100), false, default) != null,
                "expired stays denied even inside tolerance");
        }
        var first = new ClockHistory();
        Require(first.Check(grant, new(now.AddMinutes(-5), 1), false, default) != null, "before signed issuance");
        var running = new ClockHistory();
        running.Check(grant, new(now, 5000), false, default);
        Require(running.Check(grant, new(now, 35000), false, default) == null, "allow small clock adjustment");
        Require(running.Check(grant, new(now, 70000), false, default) != null, "frozen UTC cannot accumulate tolerance");
        var id = Guid.NewGuid().ToString("N");
        var dir = Path.Combine(Path.GetTempPath(), "ESVisionTest-" + id);
        var path = @"Software\ESVisionTest-" + id;
        ClockStore Open() => new(machine, dir, path);
        try
        {
            Open().Check(grant, true);
            var file = Directory.GetFiles(dir).Single();
            File.Delete(file);
            Open().Check(grant, false);
            Require(File.Exists(file), "restore missing DPAPI copy");
            Reject(() => Open().Check(grant, false, now.AddDays(2)), "persist expiry and rollback");
            var challenge = Open().Challenge;
            Require(challenge != null, "persist recovery request");
            File.WriteAllText(file, "invalid");
            Reject(() => Open().Check(grant, true), "damaged file does not unlock");
            Registry.CurrentUser.DeleteSubKeyTree(path);
            Require(Open().Challenge == challenge, "registry restored from other copy");
            var request = machine + "#" + challenge;
            var recovery = LicenseFormat.Authenticate(Sign(LicenseFormat.Payload(request, now.AddDays(3))), machine);
            Reject(() => LicenseFormat.Payload(request, null), "no permanent recovery");
            Open().Check(recovery, false);
            Require(Open().Challenge == challenge, "scan does not consume recovery");
            Open().Check(recovery, true);
            Open().Check(recovery, false);
            Require(Open().Challenge == null, "recovered license survives reopen");
            Reject(() => Open().Check(grant, true), "old expiry survives recovery");
            Reject(() => Open().Check(recovery, false, now.AddHours(1)), "new rollback");
            Reject(() => Open().Check(recovery, true), "cannot reuse recovery");
            Require(Open().Challenge != challenge, "fresh request");
        }
        finally
        {
            Registry.CurrentUser.DeleteSubKeyTree(path, false);
            if (Directory.Exists(dir))
            {
                File.Delete(Path.Combine(dir, $"clock-{machine}.dat"));
                Directory.Delete(dir);
            }
        }
    }
}
