using Microsoft.AspNetCore.Components;
using AMES.Contracts.Dto;

namespace AMES.Pda;

internal static class PdaRuntime
{
#if PDA_BROWSER
    public static bool IsBrowser => true;
    public const string PartPhotoModule = "/js/part-photo-search.js";
    public static string Version => "Web";
    public static string Build => "";
    public static Task<bool> OpenExternalAsync(Uri uri) => Task.FromResult(false);
#else
    public static bool IsBrowser => false;
    public const string PartPhotoModule = "./js/part-photo-search.js";
    public static string Version => Microsoft.Maui.ApplicationModel.AppInfo.Current.VersionString;
    public static string Build => Microsoft.Maui.ApplicationModel.AppInfo.Current.BuildString;
    public static async Task<bool> OpenExternalAsync(Uri uri)
    {
        try { return await Microsoft.Maui.ApplicationModel.Launcher.Default.OpenAsync(uri); }
        catch (Microsoft.Maui.ApplicationModel.FeatureNotSupportedException) { return false; }
    }
#endif

    public static bool AllowsManualScanInput { get; set; }

    public static Func<IReadOnlyList<LocalLabelPart>, Task<string?>>? PartTextRecognition
    {
        get
        {
#if ANDROID
            return LabelPhotoCameraPage.OpenAsync;
#else
            return null;
#endif
        }
    }

    public static void NavigateToPda(this NavigationManager navigation, string path, bool forceLoad = false, bool replace = false)
        => navigation.NavigateTo(path.TrimStart('/'), forceLoad, replace);

    public static string PdaPath(this NavigationManager navigation)
        => "/" + navigation.ToBaseRelativePath(navigation.Uri).Split('?', '#')[0];
}
