using Microsoft.AspNetCore.Components;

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

    public static Func<Task<byte[]?>>? PartPhotoCapture
    {
        get
        {
#if ANDROID
            return async () => (await Services.PdaDefectPhoto.PickAsync(true, 1, () => Task.CompletedTask))
                .FirstOrDefault()?.Bytes;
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
