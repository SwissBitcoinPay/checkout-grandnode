using Grand.Business.Core.Interfaces.Common.Directory;
using Grand.Business.Core.Interfaces.Common.Localization;

namespace Payments.Sattleme.Services;

/// <summary>What the customer is told, in their language (GrandNode's working language) and time zone.</summary>
public class CustomerMessages(ITranslationService translationService, IDateTimeService dateTimeService)
{
    /// <summary>The plugin's resource <paramref name="name" /> in the working language.</summary>
    public virtual string Text(string name)
    {
        return translationService.GetResource(SattlemeDefaults.ResourcePrefix + name);
    }

    /// <summary>Why no invoice is made (<paramref name="made" />'s refusal), in the working language.</summary>
    public virtual string Refusal(MakeResult made)
    {
        ArgumentNullException.ThrowIfNull(made);
        var text = Text(made.Refusal ?? "Error.Unavailable");
        if (made.RefusalArguments.Length == 0)
            return text;
        var values = made.RefusalArguments.Select(argument => argument is DateTime utc ? Time(utc) : argument).ToArray();
        try
        {
            return string.Format(CultureInfo.CurrentCulture, text, values);
        }
        catch (FormatException)
        {
            return text;
        }
    }

    /// <summary><paramref name="utc" /> as the customer reads a time: in their time zone, short.</summary>
    public virtual string Time(DateTime utc)
    {
        var local = dateTimeService.ConvertToUserTime(utc, DateTimeKind.Utc);
        return local.ToString("t", CultureInfo.CurrentCulture);
    }
}
