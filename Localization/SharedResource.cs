using System.Globalization;
using System.Resources;

namespace RentRoad;

/// <summary>
/// Identifies the shared resources for dependency injection and existing static presentation helpers.
/// </summary>
public sealed class SharedResource
{
    private static readonly ResourceManager resources = new(
        "RentRoad.Resources.SharedResource",
        typeof(SharedResource).Assembly);

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string FirstDayLabel => Get("Availability.FirstDay");

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string LastDayLabel => Get("Availability.LastDay");

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string FirstDayRequired => Get("Availability.FirstDayRequired");

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string LastDayRequired => Get("Availability.LastDayRequired");

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string ImageFileRequired => Get("ListingImages.FileRequired");

    /// <summary>
    /// Provides resource-backed metadata for direct and MVC annotation validation.
    /// </summary>
    public static string ImageOrderRequired => Get("ListingImages.OrderRequired");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string RegisterDisplayName => Get("Account.Username");

    public static string UsernameRules => Get("Account.UsernameRules");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string RegisterEmail => Get("Identity.Email");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string RegisterPassword => Get("Identity.Password");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string RegisterConfirmPassword => Get("Identity.ConfirmPassword");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string RequiredField => Get("Validation.Required");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string MaximumLength => Get("Validation.MaximumLength");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string PasswordLength => Get("Identity.PasswordLength");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string EmailAddressInvalid => Get("Identity.EmailAddressInvalid");

    /// <summary>
    /// Provides standard resource-backed account validation metadata.
    /// </summary>
    public static string PasswordsDiffer => Get("Identity.PasswordsDiffer");

    /// <summary>
    /// Provides resource-backed rental form display metadata.
    /// </summary>
    public static string RentalPickupTimeLabel => Get("RentalRequest.PickupTime");

    /// <summary>
    /// Provides resource-backed rental form display metadata.
    /// </summary>
    public static string RentalReturnTimeLabel => Get("RentalRequest.ReturnTime");

    /// <summary>
    /// Provides resource-backed rental form display metadata.
    /// </summary>
    public static string RentalDurationLabel => Get("RentalRequest.Duration");

    /// <summary>
    /// Provides resource-backed rental form display metadata.
    /// </summary>
    public static string RentalEstimateLabel => Get("RentalRequest.EstimatedTotal");

    /// <summary>
    /// Resolves presentation text in the request UI culture, preserving a detectable key fallback.
    /// </summary>
    /// <param name="key">The shared resource key to resolve.</param>
    /// <param name="arguments">The values used to format the resource text, when supplied.</param>
    /// <returns>The resource text formatted in the current culture, or the key when no resource is found.</returns>
    public static string Get(string key, params object[] arguments)
    {
        var value = resources.GetString(key, CultureInfo.CurrentUICulture) ?? key;

        return arguments.Length == 0 ? value : string.Format(CultureInfo.CurrentCulture, value, arguments);
    }

    /// <summary>
    /// Provides resource-backed replacement email metadata.
    /// </summary>
    public static string AccountNewEmail => Get("Account.NewEmail");

    /// <summary>
    /// Provides resource-backed current password metadata.
    /// </summary>
    public static string AccountCurrentPassword => Get("Account.CurrentPassword");

    /// <summary>
    /// Provides resource-backed replacement password metadata.
    /// </summary>
    public static string AccountNewPassword => Get("Account.NewPassword");

    /// <summary>
    /// Provides safe validation feedback for an invalid availability identity.
    /// </summary>
    public static string EditorRangeChanged => Get("ListingEditor.RangeChanged");
}
