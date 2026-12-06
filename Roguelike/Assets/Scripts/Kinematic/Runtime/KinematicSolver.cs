using Kinematic.Data;
using Kinematic.Interface;
using System;
using System.Collections.Generic;
using UnityEngine;

namespace Kinematic.Runtime
{
    internal sealed class KinematicSolver
    {
        // Initial과 Ghost 복구는 각각 원래 우선순위에서 시작하며, 보정 중 전달된 값은 해당 단계에서만 사용한다.
        private readonly List<int> overlapPushPriorities = new();
        // 쿼리 결과 캐싱용 리스트
        private readonly List<KinematicBody> queryResult = new();
        // 정적 바디
        private readonly IQueryOnlyQuadTree<KinematicBody> staticBodies;
        // 동적 바디
        private readonly IReadOnlyList<KinematicBody> dynamicBodies;
        // Solver
        private readonly IKinematicMovementSolver movementSolver;
        private readonly Action<KinematicBody, KinematicBody> onTriggerContact;
        private HashSet<(KinematicBody Body, KinematicBody Other)> previousTriggers = new();
        private HashSet<(KinematicBody Body, KinematicBody Other)> currentTriggers = new();
        // 충돌 모드
        private CollisionDetection CollisionDetection => KinematicWorld.Settings.CollisionDetection;
        // Overlap 해소 모드
        private OverlapResolutionMode OverlapResolutionMode => KinematicWorld.Settings.OverlapResolutionMode;
        // Overlap 해소 시도 최대 횟수
        private const int MaxSolverIterationCount = 2;

        internal KinematicSolver(IQueryOnlyQuadTree<KinematicBody> statics, IReadOnlyList<KinematicBody> dynamics)
        {
            staticBodies = statics;
            dynamicBodies = dynamics;
            onTriggerContact = RecordTriggerContact;
            movementSolver = CollisionDetection == CollisionDetection.Sweep ? new KinematicSweepSolver(statics, dynamics) : new KinematicDiscreteSolver(statics, dynamics);
        }

        internal void Solve()
        {
            KinematicBodyExtension.RefreshCollisionMasks();

            // Teleport 요청이 있다면 Teleport부터 적용한다.
            HandleTeleport();

            // 트리거는 이 단계의 실제 겹침만 기록한다. 이동 경로에서 통과한 대상은 포함하지 않는다.
            // Teleport로 인한 겹침과 Solving 전부터 겹친 상태를 Solving 전에 일괄 해소한다.
            SolveOverlapCollisions();

            // 이동 요청을 적용하며 충돌을 해소한다.
            movementSolver.Solve();
            
            // 다이나믹 바디들의 트랜스폼을 이동 및 충돌이 해소된 위치로 동기화한다.
            SyncDynamicTransforms();

            // 트리거 이벤트 발행
            NotifyTriggerEvents();
        }

        private void RecordTriggerContact(KinematicBody body, KinematicBody other)
        {
            currentTriggers.Add((body, other));
        }

        private void NotifyTriggerEvents()
        {
            // 이번 접촉에는 Enter/Stay, 이전에만 있던 접촉에는 Exit를 전달한다.
            foreach (var pair in currentTriggers)
            {
                if (previousTriggers.Contains(pair))
                {
                    pair.Body.NotifyTriggerStay(pair.Other);
                    pair.Other.NotifyTriggerStay(pair.Body);
                }
                else
                {
                    pair.Body.NotifyTriggerEnter(pair.Other);
                    pair.Other.NotifyTriggerEnter(pair.Body);
                }
            }

            foreach (var pair in previousTriggers)
            {
                if (currentTriggers.Contains(pair))
                {
                    continue;
                }

                pair.Body.NotifyTriggerExit(pair.Other);
                pair.Other.NotifyTriggerExit(pair.Body);
            }

            var reusable = previousTriggers;
            reusable.Clear();
            
            previousTriggers = currentTriggers;
            currentTriggers = reusable;
        }

        private void HandleTeleport()
        {
            foreach (var body in dynamicBodies)
            {
                body.ApplyTeleport();
            }
        }

        private void SolveOverlapCollisions()
        {
            foreach (var body in dynamicBodies)
            {
                overlapPushPriorities.Add((int)body.Priority);
            }

            for (var iteration = 0; iteration < MaxSolverIterationCount; iteration++)
            {
                var hasDynamicStaticCollision = SolveDynamicStaticOverlaps();
                var hasDynamicDynamicCollision = SolveDynamicDynamicOverlaps();

                if (hasDynamicStaticCollision == false && hasDynamicDynamicCollision == false)
                {
                    break;
                }
            }

            foreach (var body in dynamicBodies)
            {
                body.NeedTriggerRecovery = false;
            }

            overlapPushPriorities.Clear();
        }

        private bool SolveDynamicStaticOverlaps()
        {
            var hasCollision = false;

            for (var bodyIndex = 0; bodyIndex < dynamicBodies.Count; bodyIndex++)
            {
                var dynamicBody = dynamicBodies[bodyIndex];
                staticBodies.Query(dynamicBody.Bounds, queryResult);

                foreach (var staticBody in queryResult)
                {
                    if (dynamicBody.TryGetSolvingContact(staticBody, onTriggerContact, out var contact) == false)
                    {
                        continue;
                    }

                    ApplyOverlapCorrection(dynamicBody, contact.SeparationMtv);
                    InheritOverlapPushPriority(bodyIndex, int.MaxValue, contact.SeparationMtv);
                    hasCollision = true;
                }
            }

            return hasCollision;
        }

        private bool SolveDynamicDynamicOverlaps()
        {
            var hasCollision = false;

            for (var bodyAIndex = 0; bodyAIndex < dynamicBodies.Count; bodyAIndex++)
            {
                var bodyA = dynamicBodies[bodyAIndex];

                for (var bodyBIndex = bodyAIndex + 1; bodyBIndex < dynamicBodies.Count; bodyBIndex++)
                {
                    var bodyB = dynamicBodies[bodyBIndex];
                    // 충돌 검사
                    if (bodyA.TryGetSolvingContact(bodyB, onTriggerContact, out var contact) == false)
                    {
                        continue;
                    }

                    hasCollision = true;

                    var recoverBodyA = bodyA.NeedTriggerRecovery;
                    var recoverBodyB = bodyB.NeedTriggerRecovery;

                    var correctionA = Vector2.zero;
                    var correctionB = Vector2.zero;

                    var pushPriorityA = overlapPushPriorities[bodyAIndex];
                    var pushPriorityB = overlapPushPriorities[bodyBIndex];

                    if (pushPriorityA != pushPriorityB)
                    {
                        // 우선순위가 낮은 바디를 먼저 보정한다.
                        KinematicCollision.GetPriorityCorrections(contact, pushPriorityA, pushPriorityB, out correctionA, out correctionB);
                    }
                    // 같은 우선순위에서 한쪽만 트리거를 종료했다면 기존처럼 종료한 바디만 보정한다.
                    else if (recoverBodyA != recoverBodyB)
                    {
                        correctionA = recoverBodyA ? contact.SeparationMtv : Vector2.zero;
                        correctionB = recoverBodyB ? -contact.SeparationMtv : Vector2.zero;
                    }
                    else
                    {
                        // 일반 겹침은 두 바디가 MTV를 절반씩 나눠 받는다.
                        correctionA = contact.SeparationMtv * 0.5f;
                        correctionB = -contact.SeparationMtv * 0.5f;
                    }

                    ApplyOverlapCorrection(bodyA, correctionA);
                    ApplyOverlapCorrection(bodyB, correctionB);

                    InheritOverlapPushPriority(bodyAIndex, pushPriorityB, correctionA);
                    InheritOverlapPushPriority(bodyBIndex, overlapPushPriorities[bodyAIndex], correctionB);
                }
            }

            return hasCollision;
        }

        private void InheritOverlapPushPriority(int bodyIndex, int sourcePriority, Vector2 correction)
        {
            // 겹침 보정에서는 접근 이동량이 없어도 실제 보정이 발생하면 우선순위를 전달한다.
            if (sourcePriority > overlapPushPriorities[bodyIndex] && correction.sqrMagnitude > 0f)
            {
                overlapPushPriorities[bodyIndex] = sourcePriority;
            }
        }

        private void ApplyOverlapCorrection(KinematicBody body, Vector2 correction)
        {
            if (OverlapResolutionMode == OverlapResolutionMode.Smooth)
            {
                body.ApplySmoothCorrection(correction);
            }
            else
            {
                body.ApplyCorrection(correction);
            }
        }

        private void SyncDynamicTransforms()
        {
            foreach (var body in dynamicBodies)
            {
                body.SyncTransform();
            }
        }

        internal void Dispose()
        {
            overlapPushPriorities.Clear();
            movementSolver.Dispose();
        }
    }
}
