using FMOpenEditor.Core.Model;

namespace FMOpenEditor.Core.Editing;

/// <summary>
/// Derives the FM personality archetype label from a player's hidden personality attributes (1–20),
/// matching standard FM personality precedence rules.
/// </summary>
public static class PersonalityClassifier
{
    public static string Classify(EditorSession session, Entity player)
    {
        int Get(string key, int fallback = 10) => session.TryRead(player, key) is int v ? v : fallback;
        return Classify(
            ambition: Get("Personality.Ambition"),
            loyalty: Get("Personality.Loyalty"),
            pressure: Get("Personality.Pressure"),
            professionalism: Get("Personality.Professionalism"),
            sportsmanship: Get("Personality.Sportsmanship"),
            temperament: Get("Personality.Temperament"),
            controversy: Get("Personality.Controversy"),
            determination: Get("Attr.Determination"));
    }

    public static string Classify(
        int ambition, int loyalty, int pressure, int professionalism,
        int sportsmanship, int temperament, int controversy, int determination)
    {
        if (determination >= 14 && ambition >= 12 && loyalty >= 15 && pressure >= 14 &&
            professionalism >= 15 && sportsmanship >= 15 && temperament >= 15)
            return "Model Citizen";
        if (professionalism >= 20 && temperament >= 10) return "Model Professional";
        if (professionalism >= 18 && determination >= 15) return "Resolute";
        if (determination >= 15 && ambition >= 12 && professionalism >= 15) return "Driven";
        if (professionalism >= 18 && determination <= 14) return "Professional";
        if (pressure >= 15 && determination >= 15 && professionalism >= 15) return "Perfectionist";
        if (determination >= 15 && pressure >= 15 && sportsmanship >= 1 && temperament >= 10 && professionalism >= 11)
            return "Resolute";
        if (pressure >= 16 && professionalism >= 11 && temperament >= 11) return "Spirited";
        if (professionalism >= 15 && determination <= 17) return "Fairly Professional";
        if (ambition >= 16 && loyalty <= 9) return "Ambitious";
        if (determination >= 15 && ambition >= 10) return "Fairly Determined";
        if (loyalty >= 18 && ambition <= 7) return "Devoted";
        if (loyalty >= 15 && ambition <= 10) return "Loyal";
        if (sportsmanship >= 18) return "Sporting";
        if (temperament >= 16 && pressure >= 15 && controversy <= 5) return "Jovial";
        if (ambition >= 16 && professionalism <= 6) return "Fickle";
        if (professionalism <= 4) return "Slack";
        if (professionalism <= 6 && determination <= 9) return "Unambitious";
        if (temperament <= 5) return "Temperamental";
        return "Balanced";
    }
}
