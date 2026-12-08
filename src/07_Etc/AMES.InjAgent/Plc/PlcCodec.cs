namespace AMES.InjAgent.Plc;

/// <summary>
/// 사출기 Modbus 레지스터 디코더.
/// 기본 규칙은 원본 Ax.Injection_Agent(Main.cs ReadLongInt/ReadFloat/ReadAscii)와
/// PLC_Simulator(core/encoders.py)가 합의한 워드 페어-스왑 규칙:
/// NModbus 가 돌려주는 ushort[] 에서는 "레지스터 0 = 최하위 워드"가 된다.
/// 12-04 부터 워드·바이트 순서를 <see cref="ModbusMap"/> 설정으로 바꿀 수 있다(highFirst = 일반 Modbus 관례).
/// </summary>
public static class PlcCodec
{
    /// <summary>LONG — 4워드(64비트) 또는 2워드(32비트, 부호 있음).</summary>
    public static long ToInt64(ReadOnlySpan<ushort> regs, bool highFirst = false)
    {
        if (regs.Length == 2)
        {
            uint u = highFirst ? (uint)regs[0] << 16 | regs[1] : regs[0] | (uint)regs[1] << 16;
            return unchecked((int)u);
        }
        if (regs.Length < 4) throw new ArgumentException("LONG needs 2 or 4 registers", nameof(regs));
        ulong v = 0;
        for (int i = 0; i < 4; i++)
        {
            int shift = highFirst ? (3 - i) * 16 : i * 16;
            v |= (ulong)regs[i] << shift;
        }
        return unchecked((long)v);
    }

    public static float ToFloat(ReadOnlySpan<ushort> regs, bool highFirst = false)
    {
        if (regs.Length < 2) throw new ArgumentException("FLOAT needs 2 registers", nameof(regs));
        uint bits = highFirst ? (uint)regs[0] << 16 | regs[1] : regs[0] | (uint)regs[1] << 16;
        return BitConverter.UInt32BitsToSingle(bits);
    }

    public static string ToAscii(ReadOnlySpan<ushort> regs, bool highFirst = false)
    {
        var chars = new char[regs.Length * 2];
        for (int i = 0; i < regs.Length; i++)
        {
            char lo = (char)(regs[i] & 0xFF), hi = (char)(regs[i] >> 8);
            chars[i * 2]     = highFirst ? hi : lo;
            chars[i * 2 + 1] = highFirst ? lo : hi;
        }
        return new string(chars).TrimEnd('\0');
    }

    /// <summary>금형명 전체 비교용 — 공백·'-' 를 뗀다(마스터 쪽도 같게 뗀다).</summary>
    public static string NormalizeMoldName(string raw)
        => new(raw.Where(c => c != '-' && !char.IsWhiteSpace(c)).ToArray());

    /// <summary>
    /// 금형코드 원문 → (금형코드, 색상코드). 색상 = 뒤 3자리,
    /// 금형 = '-' 제거 후 색상 문자열 제거 (원본 Main.cs:452-453 규칙 유지).
    /// 주의: 색상 문자열이 금형코드 부분에 부분일치하면 그 부분까지 함께 제거된다
    /// (원본과 동일한 동작 — 정합성 유지를 위해 고치지 말 것).
    /// </summary>
    public static (string MoldCode, string ColorCode) SplitMoldColor(string raw)
    {
        raw = raw.Trim();
        if (raw.Length <= 3) return (string.Empty, string.Empty);
        string color = raw[^3..];
        string mold  = raw.Replace("-", "").Replace(color, "");
        return (mold, color);
    }
}
