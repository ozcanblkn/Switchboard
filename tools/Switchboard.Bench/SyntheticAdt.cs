using System.Globalization;

namespace Switchboard.Bench;

/// <summary>
/// Made-up ADT messages shaped like a real admission feed: MSH, EVN, PID, NK1, PV1, AL1 and DG1, about 700 bytes
/// each. Values vary with the sequence number so the store and its full-text index see distinct content, as they
/// would in production, instead of the same row compressed into the page cache.
/// </summary>
public static class SyntheticAdt
{
    private static readonly string[] Family = ["Doe", "Roe", "Poe", "Moe", "Loe", "Kaya", "Yilmaz", "Demir", "Stone", "Rivers"];
    private static readonly string[] Given = ["Jane", "John", "Alex", "Sam", "Deniz", "Ece", "Kim", "Robin", "Lee", "Noor"];
    private static readonly string[] Events = ["A01", "A02", "A03", "A08"];
    private static readonly string[] Wards = ["ICU", "CCU", "MED", "SUR", "PED"];

    public static string Create(long sequence)
    {
        var n = sequence;
        var trigger = Events[n % Events.Length];
        var family = Family[n % Family.Length];
        var given = Given[n / Family.Length % Given.Length];
        var ward = Wards[n % Wards.Length];
        var mrn = (100000 + n).ToString(CultureInfo.InvariantCulture);
        var control = "BENCH" + n.ToString("D9", CultureInfo.InvariantCulture);
        var birth = new DateOnly(1940, 1, 1).AddDays((int)(n * 37 % 29000)).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var sex = n % 2 == 0 ? "F" : "M";
        return
            $"MSH|^~\\&|HIS|NORTH|SB|NORTH|20270101120000||ADT^{trigger}^ADT_A01|{control}|P|2.5|||AL|NE\r" +
            $"EVN|{trigger}|20270101120000|||OP1234^Nurse^Night\r" +
            $"PID|1||{mrn}^^^NORTH^MR~{mrn}9^^^NORTH^PI||{family}^{given}^Q^^^^L||{birth}|{sex}|||{n % 900 + 1} Harbour Road^^Northport^^{10000 + n % 89999}^XX^H||555-{n % 10000:D4}^PRN^PH|||S||ACC{mrn}\r" +
            $"NK1|1|{family}^Pat|SPO^Spouse|{n % 900 + 1} Harbour Road^^Northport|555-{(n + 17) % 10000:D4}\r" +
            $"PV1|1|I|{ward}^{n % 40 + 1:D2}^{(char)('A' + n % 4)}^NORTH||||1234^Attending^Alice|||MED||||ADM|||||V{mrn}|||||||||||||||||||||||||20270101115500\r" +
            $"AL1|1|DA|PCN^Penicillin^LOCAL|MO|Rash\r" +
            $"DG1|1||I10^Essential hypertension^I10||20270101|A\r";
    }
}
