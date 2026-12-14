namespace AMES.Pda.Services;

internal sealed record PdaDefectPhoto(byte[] Bytes, string ContentType)
{
    public string Preview { get; } = $"data:{ContentType};base64,{Convert.ToBase64String(Bytes)}";

    public static Task<IReadOnlyList<PdaDefectPhoto>> PickAsync(bool capture, int remaining, Func<Task> onPreparing)
        => throw new NotSupportedException("Use the browser photo picker.");
}
