using AMES.Contracts.Dto;
using Microsoft.Maui.Media;
using Microsoft.Maui.Storage;
using Microsoft.Maui.ApplicationModel;

namespace AMES.Pda.Services;

internal sealed record PdaDefectPhoto(byte[] Bytes, string ContentType)
{
    public string Preview { get; } = $"data:{ContentType};base64,{Convert.ToBase64String(Bytes)}";

    public static async Task<IReadOnlyList<PdaDefectPhoto>> PickAsync(bool capture, int remaining, Func<Task> onPreparing)
    {
        if (remaining <= 0) return [];
        if (capture)
        {
            if (!MediaPicker.Default.IsCaptureSupported)
                throw new InvalidOperationException("No camera is available. Use Select Photo instead.");
            var file = await MainThread.InvokeOnMainThreadAsync(() =>
                MediaPicker.Default.CapturePhotoAsync(new MediaPickerOptions
                {
                    MaximumWidth = 1600, MaximumHeight = 1600, CompressionQuality = 80,
                    RotateImage = true, PreserveMetaData = false
                }));
            if (file is null) return [];
            await onPreparing();
            return [await ReadAsync(file)];
        }

        var options = new PickOptions { FileTypes = FilePickerFileType.Images, PickerTitle = "Select defect photos" };
        if (remaining == 1)
        {
            var file = await MainThread.InvokeOnMainThreadAsync(() => FilePicker.Default.PickAsync(options));
            if (file is null) return [];
            await onPreparing();
            return [await ReadAsync(file)];
        }
        var files = await MainThread.InvokeOnMainThreadAsync(() => FilePicker.Default.PickMultipleAsync(options));
        var selected = files?.OfType<FileResult>().Take(remaining + 1).ToArray() ?? [];
        if (selected.Length > remaining)
            throw new InvalidOperationException($"Select up to {remaining} more photos.");
        if (selected.Length == 0) return [];
        await onPreparing();
        var photos = new List<PdaDefectPhoto>(selected.Length);
        foreach (var file in selected) photos.Add(await ReadAsync(file));
        return photos;
    }

    private static async Task<PdaDefectPhoto> ReadAsync(FileResult file)
    {
        await using var input = await file.OpenReadAsync();
        using var output = new MemoryStream();
        var buffer = new byte[81920];
        int count;
        while ((count = await input.ReadAsync(buffer)) > 0)
        {
            if (output.Length + count > PdaFgDefectPhoto.MaxBytes)
                throw new InvalidOperationException("Photo is larger than 3 MB. Take a new photo or select a smaller JPEG/PNG image.");
            output.Write(buffer, 0, count);
        }
        var bytes = output.ToArray();
        var type = bytes.Length > 8 && bytes[0] == 137 && bytes[1] == 80 ? "image/png"
            : bytes.Length > 3 && bytes[0] == 255 && bytes[1] == 216 ? "image/jpeg" : null;
        if (type is null) throw new InvalidOperationException("Select a JPEG or PNG defect photo.");
        return new(bytes, type);
    }
}
