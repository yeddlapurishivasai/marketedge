using System.Text;
using MarketEdge.Api.Models;

namespace MarketEdge.Api.Services;

internal static class TelegramMessageFormatting
{
    internal static TelegramFormattedMessage Render(string template)
    {
        var text = new StringBuilder();
        var entities = new List<TelegramTextEntity>();
        int? boldStart = null;
        for (var i = 0; i < template.Length; i++)
        {
            if (template[i] == '*' && i + 1 < template.Length && template[i + 1] == '*')
            {
                if (boldStart is { } start)
                {
                    if (text.Length == start) throw new ArgumentException("Empty Telegram bold heading.", nameof(template));
                    entities.Add(new("bold", start, text.Length - start));
                    boldStart = null;
                }
                else boldStart = text.Length;
                i++;
            }
            else text.Append(template[i]);
        }
        if (boldStart.HasValue) throw new ArgumentException("Unclosed Telegram bold heading.", nameof(template));
        return new(text.ToString(), entities);
    }
}
