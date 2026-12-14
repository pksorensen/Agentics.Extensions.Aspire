using System.Text;
using System.Text.Json;

namespace AIPlatform.Emulator.Tests;

/// <summary>What a request reserves against its token limits (spec §9.7 [D9.7-7]): its text, not its JSON syntax or
/// the bytes of its images, plus its output budget.</summary>
public sealed class ReservationTests
{
    private static long Of(object body) => Reservation.Of(JsonSerializer.SerializeToUtf8Bytes(body));

    [Fact]
    public void Text_is_reserved_at_half_its_bytes_plus_the_output_budget()
    {
        var text = new string('a', 10_000);
        var r = Of(new { model = "m", max_tokens = 100, messages = new[] { new { role = "user", content = text } } });
        // 10,000 bytes of content plus the member names and values around it, halved, plus 100.
        Assert.InRange(r, 5_000 + 100, 5_000 + 100 + 30);
    }

    [Fact]
    public void An_inline_image_is_reserved_by_count_not_by_its_base64_size()
    {
        var data = Convert.ToBase64String(new byte[750_000]);   // a 1 MB base64 image
        var messages = Of(new
        {
            model = "m", max_tokens = 100,
            messages = new[] { new { role = "user", content = new object[] { new { type = "image", source = new { type = "base64", media_type = "image/png", data } } } } },
        });
        Assert.InRange(messages, Reservation.ImageTokens + 100, Reservation.ImageTokens + 100 + 50);

        var chat = Of(new
        {
            model = "m", max_completion_tokens = 100,
            messages = new[] { new { role = "user", content = new object[] { new { type = "image_url", image_url = new { url = "data:image/png;base64," + data } } } } },
        });
        Assert.InRange(chat, Reservation.ImageTokens + 100, Reservation.ImageTokens + 100 + 50);

        // A PDF is text the upstream extracts: its bytes count.
        var pdf = Of(new
        {
            model = "m", max_tokens = 100,
            messages = new[] { new { role = "user", content = new object[] { new { type = "document", source = new { type = "base64", media_type = "application/pdf", data } } } } },
        });
        Assert.True(pdf > 500_000, pdf.ToString());
    }

    [Fact]
    public void Without_a_budget_the_default_applies_and_unreadable_bytes_all_count()
    {
        Assert.InRange(Of(new { model = "m", messages = new[] { new { role = "user", content = "Hej" } } }),
            Reservation.DefaultOutputBudget, Reservation.DefaultOutputBudget + 20);
        Assert.Equal(1000 + Reservation.DefaultOutputBudget, Reservation.Of(Encoding.UTF8.GetBytes(new string('{', 1000))));
    }
}
