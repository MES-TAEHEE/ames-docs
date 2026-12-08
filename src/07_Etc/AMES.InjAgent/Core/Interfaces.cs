using AMES.Contracts.Dto;

namespace AMES.InjAgent.Core;

/// <summary>사출기 (Modbus TCP) 읽기 전용 시야. 실패 시 예외 → 폴러가 잡아서 로그.</summary>
public interface IInjectionMachine
{
    bool Connected { get; }
    bool EnsureConnected();
    long   ReadShotCount();          // 기본 주소 5000, LONG (설비별 설정 ModbusMap)
    string ReadMoldCode();           // 기본 주소 5330, ASCII 6워드
    long   ReadLong(int address);    // 사출조건 LONG
    float  ReadFloat(int address);   // 사출조건 FLOAT

    /// <summary>소켓 해제 (Dispose 와 달리 이후 EnsureConnected 로 재접속 가능).</summary>
    void Disconnect();
}

/// <summary>취출로봇 (FEnet) 링크. D영역 베이스 5000, 48워드 블록 캐시 기반.</summary>
public interface IRobotLink
{
    bool Connected { get; }
    bool EnsureConnected();
    bool RefreshBlock();                       // D5000~D5047 블록 읽기 → 캐시
    int  ReadBit(int word, int bit);           // 캐시에서 비트 (오류 -1)
    bool WriteBit(int point, bool on);         // 베이스 5000 + point (32=D5002.0, 33=D5002.1)
    bool WriteString(int wordAddr, string value); // CP949, %DB{addr*2}

    /// <summary>소켓 해제 (Dispose 와 달리 이후 EnsureConnected 로 재접속 가능).</summary>
    void Disconnect();
}

/// <summary>DB 저장소 시야 (Repository 어댑터). Task 7/8 에서 구현.</summary>
public interface IInjAgentStore
{
    /// <summary>금형+색상의 캐비티 목록. <paramref name="colorCode"/> 가 비어 있으면 <paramref name="moldCode"/> 는 장비 금형명 전체(공백·'-' 뗀 것) — 마스터 금형코드+색상과 같은 항목.</summary>
    List<MoldItemDto> GetMoldItems(string moldCode, string colorCode);
    (int LotId, string LotCode) CreateRawLot(string lineId, string equipId, MoldItemDto map, long machineShotCount);
    void SaveInspection(int lotId, string equipId, string cavityPos,
                        string shortMold, string weldLine, string gas, string weight, bool overallNg);
    void MarkNgBlocked(int lotId);

    /// <summary>
    /// 검사 판정을 믿고 받을 수 없었던 LOT(로봇 통신이 끊긴 사이 판정이 지나감 — 12-03).
    /// 아직 RAW 면 로봇 NG 와 같이 스캔을 막아 사람이 확인하게 하고, 이미 스캔 확정됐으면 불량 등록 없이 경고만 남긴다.
    /// </summary>
    void BlockUnverified(int lotId);

    List<InjCondItemDto> GetCondItems(string lineId);
    void InsertCondLog(string lineId, string itemCode, long shotSeq, decimal? setValue, decimal? actualValue);

    /// <summary>LOT·캐비티의 검사 이력 행 수 — 저장 예외 뒤 재시도에서 이미 커밋됐는지 확인한다.</summary>
    int CountInspections(int lotId, string cavityPos);
}

/// <summary>
/// 큐 재생·번호 구간 확보에만 쓰는 DB 시야. 폴러는 <see cref="IInjAgentStore"/> 만 본다.
/// </summary>
public interface IInjAgentReplayStore : IInjAgentStore
{
    /// <summary>오프라인에서 받은 번호·샷 시각으로 LOT 을 넣는다(복구 재생).</summary>
    (int LotId, string LotCode) CreateRawLotAt(string lineId, string equipId, MoldItemDto map, long machineShotCount,
                                               string lotCode, DateTime occurredAt);

    /// <summary>LotCode 의 LotID(없으면 null) — 복구 재생에서 이미 들어간 LOT 을 확인한다.</summary>
    int? FindLotId(string lotCode);

    /// <summary>그 날·그 라인의 LotNo 구간을 확보한다(SYS_LotSeq 에서 빠져 다른 채번과 겹치지 않는다).</summary>
    AMES.Data.Services.LotNoGenerator.LotNoBlock ReserveLotNos(string lineId, DateTime date, int count);
}
