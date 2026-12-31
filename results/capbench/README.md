# capbench 2026-12-31 결과

합성 용량 시험(DocumentDB M50/M60/M80, MongoDB D8as_v6) 결과입니다. **고객 운영 수치가 아닙니다.**

- 보고서: [capbench-results-20261231.ko.md](./capbench-results-20261231.ko.md)
- 설계: [../../docs/capbench-design.ko.md](../../docs/capbench-design.ko.md)
- 시험 코드 커밋: `925d5dd19f034325123ea0742d84694429c4fddd` (모든 결과 레코드의 `codeCommit` 값)

## raw/

| 파일 | 내용 |
|---|---|
| `export-all-20261231.json`, `export-<구성><시험>.json` | Log Analytics에서 내보낸 결과 레코드(`bench.step`, `bench.verdict` 등) |
| `stages-<구성>-a.csv`, `stages-<구성>-b.csv` | 서버 지표를 자를 단계별 UTC 구간 |
| `<구성>-<시험>/summary.csv` | 단계별 서버 지표 요약(평균·최대) |
| `<구성>-<시험>/*.json` | Azure Monitor 지표 조회 원본 응답 |
| `<구성>-<시험>/commands.txt` | 조회에 쓴 명령(지표 이름, 집계, 구간) |
| `clock.txt` | 첫 유료 리소스 배포 시작 시각, 티어 변경(PATCH) 시작·완료 시각 |
| `cleanup-recheck.txt` | 연결 정리 재확인(Dispose만 vs UnregisterAndDisposeCluster) |

## 가린 값

공개 저장소이므로 Azure 구독 ID를 `<subscription-id>`로 바꿨습니다. 그 밖의 값은 원본과 같습니다. 배포 오류 로그(`deploy-*.err`)는 시험 결과가 아니므로 넣지 않았습니다.

보관하지 않은 데이터: 1초 표본(`bench.sec`), 태스크별 이벤트(`bench.cb.task`), 전이 측정 개별 오류(`bench.probe.op`). 시험 리소스와 Log Analytics 작업 영역은 삭제되어 다시 조회할 수 없습니다.
