// ---------------------------------------------------------------------------
// 기존에 Lua 로 작성된 미니게임 코드를 포트폴리오 용으로 Claude AI 를 사용하여 C#으로 변환한 코드 스니펫 이다.
// 그리드 기반 술래잡기 퍼즐.
// 헌터가 러너들을 몰아 지정된 Capture Zone 에 가두면 클리어.
// 러너의 회피 AI는 헌터 접근 축(좌/우 vs 상/하) 에 따라
// 한 타일씩 수직/수평 방향으로 도망치는 룰 기반 로직.
// 모서리/엣지/비컨 막힘 상황은 각각 전용 분기로 처리하여 AI 가 멈추지 않음.
//
// 러너가 회피를 한 번 성공할 때마다 태그 1개 소모.
// 태그가 0 이 되거나, 러너끼리 부딪히거나, 러너가 비컨으로 밀리면 실패.
// 모든 러너가 Capture Zone 에 동시에 위치하면 클리어.
// ---------------------------------------------------------------------------
using System;
using System.Collections;
using System.Collections.Generic;
using UnityEngine;

namespace Portfolio.GridChase
{
    public class GridChasePuzzleController : MonoBehaviour
    {
        // =====================================================================
        // 설정값
        // =====================================================================

        [Serializable]
        public class LevelConfig
        {
            public int MaxX = 2;
            public int MaxZ = 2;
            public int PlayerTags = 4;              // 남은 회피 허용 횟수 (원본의 hp)
            public int RequiredCaptures = 2;
            public Vector3 BeaconStartPos;
            public Vector3 PlayerStartPos;
            public List<Vector3> CaptureZones   = new();
            public List<RunnerSpawn> RunnerSpawns = new();
        }

        [Serializable]
        public class RunnerSpawn
        {
            public Transform Body;
            public int StartX;
            public int StartZ;
        }

        [SerializeField] private LevelConfig _config;
        [SerializeField] private Transform   _player;
        [SerializeField] private Transform   _beacon;
        [SerializeField] private float       _runnerMoveSpeed = 4f;
        [SerializeField] private float       _detectionRange  = 2.25f;
        [SerializeField] private float       _gridCellSize    = 4f;
        [SerializeField] private Vector3     _gridOrigin;     // 격자 (0,0) 의 월드 좌표

        // =====================================================================
        // 런타임 상태
        // =====================================================================

        public enum RunnerState { Dodge, Watch, Reset, Crashed }

        private class Runner
        {
            public Transform   Body;
            public int         CurrentX, CurrentZ;
            public Vector3     TargetPos;
            public Vector3     BackupPos;
            public RunnerState State = RunnerState.Watch;
            public bool        IsCaptured;
        }

        private readonly List<Runner> _runners = new();
        private bool    _isPlaying;
        private int     _tagsRemaining;
        private Vector3 _playerBackupPos;

        public event Action OnPuzzleCleared;
        public event Action OnPuzzleFailed;

        // =====================================================================
        // 라이프사이클
        // =====================================================================

        public void StartPuzzle()
        {
            // 러너 세팅
            _runners.Clear();
            foreach (var spawn in _config.RunnerSpawns)
            {
                spawn.Body.position = GridToWorld(spawn.StartX, spawn.StartZ);
                _runners.Add(new Runner
                {
                    Body     = spawn.Body,
                    CurrentX = spawn.StartX,
                    CurrentZ = spawn.StartZ,
                });
            }

            // 비컨 위치 세팅
            _beacon.position = _config.BeaconStartPos;

            // 헌터 위치 세팅
            _player.position = _config.PlayerStartPos;
            _tagsRemaining   = _config.PlayerTags;
            _isPlaying       = true;

            StartCoroutine(GameLoop());
        }

        public void StopPuzzle() => _isPlaying = false;

        // =====================================================================
        // 메인 업데이트 루프
        // =====================================================================

        private IEnumerator GameLoop()
        {
            while (_isPlaying)
            {
                float dt = Time.deltaTime;

                foreach (var runner in _runners)
                {
                    switch (runner.State)
                    {
                        case RunnerState.Dodge: UpdateRunnerMovement(runner, dt); break;
                        case RunnerState.Watch: DecideRunnerMove(runner);         break;
                    }
                }

                // 저프레임 이슈 때문에 감지 범위에 들어온 이후에 실제로 경로 탐색은
                // 헌터의 이전 프레임의 위치로 탐색함
                _playerBackupPos = _player.position;

                yield return null;
            }
        }

        // =====================================================================
        // AI: 러너가 어느 타일로 도망칠지 결정
        //
        //   헌터가 좌 우 에서 접근 했을 때  (|Δx| > |Δz|) -> 수직(Z축) 으로 회피
        //   헌터가 상 하 에서 접근 했을 때  (|Δx| < |Δz|) -> 수평(X축) 으로 회피
        //
        //   각 분기에서 모서리, 엣지, 비컨 막힘 상황을 따로 처리함.
        // =====================================================================

        private void DecideRunnerMove(Runner runner)
        {
            Vector3 startPos = runner.Body.position;
            Vector3 diff     = FlattenXZ(_playerBackupPos - startPos);
            if (diff.magnitude > _detectionRange) return;

            float hunterXDiff = ApproachDistance(diff.x);
            float hunterZDiff = ApproachDistance(diff.z);

            int nx = runner.CurrentX;
            int nz = runner.CurrentZ;

            // 헌터가 좌 우 에서 접근 했을 때
            if (hunterXDiff > hunterZDiff)
            {
                ApplyVerticalFlee(diff, startPos, ref nx, ref nz);
            }
            // 헌터가 상 하 에서 접근 했을 때
            else if (hunterXDiff < hunterZDiff)
            {
                ApplyHorizontalFlee(diff, startPos, ref nx, ref nz);
            }
            else
            {
                if      (diff.x >= 0) ApplyVerticalFlee  (diff, startPos, ref nx, ref nz);
                else if (diff.x <  0) ApplyVerticalFlee  (diff, startPos, ref nx, ref nz);
                else if (diff.z >= 0) ApplyHorizontalFlee(diff, startPos, ref nx, ref nz);
                else                  ApplyHorizontalFlee(diff, startPos, ref nx, ref nz);
            }

            CommitMove(runner, nx, nz);
        }

        // 헌터가 좌 우 에서 접근 했을 때 -> 러너는 Z축으로 회피
        private void ApplyVerticalFlee(Vector3 diff, Vector3 fromPos, ref int cx, ref int cz)
        {
            // 헌터가 러너보다
            bool hunterIsRight = diff.x >= 0;   // 오른쪽
            bool hunterIsUp    = diff.z >= 0;   // 위
            bool hunterIsDown  = diff.z <  0;   // 아래

            int offset = hunterIsRight ? -1 : 1;
            int maxX   = _config.MaxX;
            int maxZ   = _config.MaxZ;

            // 좌/우 회피 방향 타일에 비컨이 있는지 검사
            if (cx + offset >= 0 && cx + offset <= maxX &&
                IsGridBlocked(fromPos, GridToWorld(cx + offset, cz)))
            {
                // 러너의 z 좌표가 최 하단 일 때
                if      (cz == 0)      cz += 1;
                // 러너의 z 좌표가 최 상단 일 때
                else if (cz == maxZ)   cz -= 1;
                else if (hunterIsUp)   cz -= 1;
                else if (hunterIsDown) cz += 1;
                return;
            }

            // 러너의 좌표가 왼쪽 위 모서리 일때
            if      (cx == 0    && cz == maxZ) cz -= 1;
            // 러너의 좌표가 왼쪽 아래 모서리 일때
            else if (cx == 0    && cz == 0)    cz += 1;
            // 러너의 좌표가 오른쪽 위 모서리 일때
            else if (cx == maxX && cz == maxZ) cz -= 1;
            // 러너의 좌표가 오른쪽 아래 모서리 일때
            else if (cx == maxX && cz == 0)    cz += 1;
            // 러너의 좌표가 양쪽 끝 이지만 모서리는 아닐 때
            else if (cx == 0 || cx == maxX)
            {
                if (hunterIsUp)
                {
                    if (cz - 1 >= 0 && IsGridBlocked(fromPos, GridToWorld(cx, cz - 1))) cz += 1;
                    else                                                                cz -= 1;
                }
                else if (hunterIsDown)
                {
                    if (cz + 1 <= maxZ && IsGridBlocked(fromPos, GridToWorld(cx, cz + 1))) cz -= 1;
                    else                                                                   cz += 1;
                }
            }
            else
            {
                cx += offset;  // 일반적인 좌/우 회피
            }
        }

        // 헌터가 상 하 에서 접근 했을 때 -> 러너는 X축으로 회피
        private void ApplyHorizontalFlee(Vector3 diff, Vector3 fromPos, ref int cx, ref int cz)
        {
            bool hunterIsUp    = diff.z >= 0;
            bool hunterIsRight = diff.x >= 0;
            bool hunterIsLeft  = diff.x <  0;

            int offset = hunterIsUp ? -1 : 1;
            int maxX   = _config.MaxX;
            int maxZ   = _config.MaxZ;

            // 상/하 회피 방향 타일에 비컨이 있는지 검사
            if (cz + offset >= 0 && cz + offset <= maxZ &&
                IsGridBlocked(fromPos, GridToWorld(cx, cz + offset)))
            {
                // 러너의 x 좌표가 0 일 때
                if      (cx == 0)       cx += 1;
                // 러너의 x 좌표가 max 일 때
                else if (cx == maxX)    cx -= 1;
                else if (hunterIsRight) cx -= 1;
                else if (hunterIsLeft)  cx += 1;
                return;
            }

            // 러너의 좌표가 왼쪽 위 모서리 일때
            if      (cx == 0    && cz == maxZ) cx += 1;
            // 러너의 좌표가 왼쪽 아래 모서리 일때
            else if (cx == 0    && cz == 0)    cx += 1;
            // 러너의 좌표가 오른쪽 위 모서리 일때
            else if (cx == maxX && cz == maxZ) cx -= 1;
            // 러너의 좌표가 오른쪽 아래 모서리 일때
            else if (cx == maxX && cz == 0)    cx -= 1;
            // 러너의 좌표가 양쪽 끝 이지만 모서리는 아닐 때
            else if (cz == 0 || cz == maxZ)
            {
                if (hunterIsRight)
                {
                    if (cx - 1 >= 0 && IsGridBlocked(fromPos, GridToWorld(cx - 1, cz))) cx += 1;
                    else                                                                cx -= 1;
                }
                else if (hunterIsLeft)
                {
                    if (cx + 1 <= maxX && IsGridBlocked(fromPos, GridToWorld(cx + 1, cz))) cx -= 1;
                    else                                                                   cx += 1;
                }
            }
            else
            {
                cz += offset;  // 일반적인 상/하 회피
            }
        }

        private void CommitMove(Runner runner, int nx, int nz)
        {
            // 이미 이동 중이거나 격자 밖이면 무시
            if (runner.State == RunnerState.Dodge) return;
            if (nx < 0 || nx > _config.MaxX)       return;
            if (nz < 0 || nz > _config.MaxZ)       return;

            runner.CurrentX  = nx;
            runner.CurrentZ  = nz;
            runner.BackupPos = runner.Body.position;
            runner.TargetPos = GridToWorld(nx, nz);
            runner.State     = RunnerState.Dodge;
        }

        // =====================================================================
        // 회피 중 이동 & 충돌 처리
        // =====================================================================

        private void UpdateRunnerMovement(Runner runner, float dt)
        {
            Vector3 diff = FlattenXZ(runner.TargetPos - runner.Body.position);
            float   dist = diff.magnitude;
            Vector3 dir  = diff.normalized;

            if (dist <= 0f) return;

            float step = Mathf.Min(_runnerMoveSpeed * dt, dist);
            runner.Body.position += step * dir;

            // 이동 중 비컨과 겹치면 Reset 단계로
            if (OverlapsXZ(_beacon, runner.Body))
            {
                runner.State = RunnerState.Reset;
                StartCoroutine(ResetRunnerAfterBeacon(runner));
                return;
            }

            // 러너끼리 충돌 시 -> 즉시 실패
            foreach (var other in _runners)
            {
                if (other == runner) continue;
                if (ContainsXZ(other.Body, runner.Body.position))
                {
                    _isPlaying = false;
                    OnPuzzleFailed?.Invoke();
                    return;
                }
            }

            // 목표 타일에 도착
            if (step >= dist)
            {
                runner.Body.position = runner.TargetPos;
                runner.State         = RunnerState.Watch;
                _tagsRemaining      -= 1;

                EvaluateCapture(runner);
                EvaluateClear();

                // 태그 소진 시 실패
                if (_tagsRemaining <= 0 && _isPlaying)
                {
                    _isPlaying = false;
                    OnPuzzleFailed?.Invoke();
                }
            }
        }

        // 러너가 비컨에 막혔을 때 원래 위치로 복귀, 헌터는 가장 가까운 빈 타일로 이동
        private IEnumerator ResetRunnerAfterBeacon(Runner runner)
        {
            // 러너는 이전 위치로 복귀
            yield return MoveTo(runner.Body, runner.BackupPos, _runnerMoveSpeed);

            // 헌터는 가장 가까운 좌표로 직진 이동
            float   bestDist = float.MaxValue;
            Vector3 back     = GridToWorld(0, 0);
            for (int x = 0; x <= _config.MaxX; x++)
            for (int z = 0; z <= _config.MaxZ; z++)
            {
                Vector3 wp = GridToWorld(x, z);
                if (wp == runner.BackupPos) continue;

                float d = FlattenXZ(_playerBackupPos - wp).magnitude;
                if (d < bestDist) { bestDist = d; back = wp; }
            }
            yield return MoveTo(_player, back, _runnerMoveSpeed);

            // 이동 수는 소모되지 않음
            (runner.CurrentX, runner.CurrentZ) = WorldToGrid(runner.BackupPos);
            runner.State = RunnerState.Watch;
        }

        // =====================================================================
        // 격자 유틸리티
        // =====================================================================

        // 2-pass 검사:
        //   1) 그리드의 크기로 비컨 검사
        //   2) 러너의 충돌 범위로 재 검사
        private bool IsGridBlocked(Vector3 from, Vector3 to)
        {
            Bounds beaconBounds = GetBoundsXZ(_beacon);

            Bounds coarse = new Bounds(from, new Vector3(2f, 1f, 2f));
            if (!SweepOverlap(coarse, to - from, beaconBounds)) return false;

            Bounds fine = new Bounds(from, new Vector3(1.1f, 0.75f, 1.1f));
            return SweepOverlap(fine, to - from, beaconBounds);
        }

        private Vector3 GridToWorld(int x, int z)
            => _gridOrigin + new Vector3(x * _gridCellSize, 0f, z * _gridCellSize);

        private (int x, int z) WorldToGrid(Vector3 pos)
        {
            Vector3 local = pos - _gridOrigin;
            return (Mathf.FloorToInt(Mathf.Abs(local.x) / _gridCellSize),
                    Mathf.FloorToInt(Mathf.Abs(local.z) / _gridCellSize));
        }

        // 셀 반 칸 이내이면 0, 그 외에는 셀 개수 단위로 반환 (원본의 get_leader_x/z_diff)
        private float ApproachDistance(float axisDelta)
        {
            float half = _gridCellSize * 0.5f;
            float abs  = Mathf.Abs(axisDelta);
            return abs < half ? 0f : (abs - half) / _gridCellSize;
        }

        // =====================================================================
        // 승리 / 실패 판정
        // =====================================================================

        private void EvaluateCapture(Runner runner)
        {
            runner.IsCaptured = false;
            foreach (Vector3 zone in _config.CaptureZones)
            {
                var (zx, zz) = WorldToGrid(zone);
                if (runner.CurrentX == zx && runner.CurrentZ == zz)
                {
                    runner.IsCaptured = true;
                    return;
                }
            }
        }

        private void EvaluateClear()
        {
            int captured = 0;
            foreach (var r in _runners) if (r.IsCaptured) captured++;

            if (captured >= _config.RequiredCaptures && _isPlaying)
            {
                _isPlaying = false;
                OnPuzzleCleared?.Invoke();
            }
        }

        // =====================================================================
        // 기하 유틸리티
        // =====================================================================

        private static Vector3 FlattenXZ(Vector3 v) => new Vector3(v.x, 0f, v.z);

        private static Bounds GetBoundsXZ(Transform t)
        {
            var col = t.GetComponent<Collider>();
            return col != null ? col.bounds : new Bounds(t.position, Vector3.one);
        }

        private static bool OverlapsXZ(Transform a, Transform b)
        {
            Bounds ba = GetBoundsXZ(a);
            Bounds bb = GetBoundsXZ(b);
            return  ba.max.x >= bb.min.x && ba.min.x <= bb.max.x
                &&  ba.max.z >= bb.min.z && ba.min.z <= bb.max.z;
        }

        private static bool ContainsXZ(Transform a, Vector3 pos)
        {
            Bounds ba = GetBoundsXZ(a);
            return pos.x >= ba.min.x && pos.x <= ba.max.x
                && pos.z >= ba.min.z && pos.z <= ba.max.z;
        }

        private static bool SweepOverlap(Bounds start, Vector3 sweep, Bounds target)
        {
            Bounds swept = start;
            swept.Encapsulate(new Bounds(start.center + sweep, start.size));
            return swept.Intersects(target);
        }

        private static IEnumerator MoveTo(Transform t, Vector3 dest, float speed)
        {
            while ((t.position - dest).sqrMagnitude > 0.01f)
            {
                t.position = Vector3.MoveTowards(t.position, dest, speed * Time.deltaTime);
                yield return null;
            }
            t.position = dest;
        }
    }
}
