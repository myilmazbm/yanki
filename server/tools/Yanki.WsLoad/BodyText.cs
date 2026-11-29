using System.Text;

namespace Yanki.WsLoad;

/// <summary>
/// Bodies of generated messages: log-normal length (median 40 UTF-16 units, at most 4,000) over a Turkish-weighted
/// alphabet, the same shape the seed writes. Not readable text.
/// </summary>
internal static class BodyText
{
    private const string Alphabet = "aaaaaaaaaaaeeeeeeeeeiiiiiiiiinnnnnnnrrrrrrlllllllıııııkkkkkdddddmmmmyyyuuuttttsssbbboooüüşşzzgçhğvcöpf     ";

    public static string Next()
    {
        double u1 = 1.0 - Random.Shared.NextDouble();
        double u2 = Random.Shared.NextDouble();
        double gaussian = Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2.0 * Math.PI * u2);
        int length = (int)Math.Clamp(Math.Round(40 * Math.Exp(gaussian)), 1, 4_000);
        var text = new StringBuilder(length);
        for (int i = 0; i < length; i++)
        {
            text.Append(Alphabet[Random.Shared.Next(Alphabet.Length)]);
        }

        // The protocol refuses an empty body; a body of spaces only is still a body.
        text[0] = 'A';
        return text.ToString();
    }
}
