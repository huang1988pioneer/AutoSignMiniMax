using MiniMaxFlow;
using System.Globalization;

void Verify(string utc, string? resume, bool paused, string expected)
{
    var result = CheckInSchedule.Calculate(DateTimeOffset.Parse(utc, CultureInfo.InvariantCulture), resume);
    if (result.Paused != paused || result.NextTrigger.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture) != expected)
        throw new Exception($"At {utc} with resume date {resume}, got {result}");
}

Verify("2026-12-18T17:15Z", null, true, "2027-01-01 05:00");
Verify("2026-12-31T16:00Z", null, false, "2027-01-01 05:00");
Verify("2027-01-01T00:00Z", "", false, "2027-01-01 08:18");
Verify("2027-01-01T00:18Z", null, false, "2027-01-01 09:19");
Verify("2027-01-01T03:00Z", "2027-02-01", true, "2027-02-01 05:00");
Verify("2027-01-31T16:00Z", "2027-02-01", false, "2027-02-01 05:00");
Verify("2027-12-31T13:00Z", "2027-02-01", false, "2028-01-01 05:00");
try
{
    CheckInSchedule.Calculate(DateTimeOffset.Parse("2027-03-01T00:00Z"), "invalid");
    throw new Exception("Invalid resume date must not imply an active schedule.");
}
catch (FormatException) { }
Console.WriteLine("8 schedule checks passed");
