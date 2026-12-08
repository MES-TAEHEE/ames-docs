namespace AMES.InjAgent.Core;

/// <summary>취출 로봇 통신을 쓰지 않는 설비(RobotEnabled=false) — 연결을 시도하지 않는다.</summary>
public sealed class NoRobotLink : IRobotLink
{
    public bool Connected => false;
    public bool EnsureConnected() => false;
    public bool RefreshBlock() => false;
    public int  ReadBit(int word, int bit) => -1;
    public bool WriteBit(int point, bool on) => false;
    public bool WriteString(int wordAddr, string value) => false;
    public void Disconnect() { }
}
