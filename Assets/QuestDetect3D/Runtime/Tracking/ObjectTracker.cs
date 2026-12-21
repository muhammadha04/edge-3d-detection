// Associates per-frame box observations with persistent tracks and manages their lifecycle.
using System;
using System.Collections.Generic;
using UnityEngine;

namespace QuestDetect3D
{
    public sealed class ObjectTracker
    {
        private const int MaxTracks = 16;
        /// <summary>An unmatched observation starts a new track only above this quality.</summary>
        private const float NewTrackMinQuality = 0.05f;
        /// <summary>Two tracks merge when their centres are closer than this share of the smaller association gate.</summary>
        private const float MergeGateShare = 0.5f;
        private const float TentativeTimeoutSec = 4f;
        private const float LowConfidenceRemoveSec = 4f;
        private const float RemoveConfidence = 0.18f;

        private readonly List<TrackedObject> m_tracks = new List<TrackedObject>();
        private readonly List<int> m_order = new List<int>();

        public IReadOnlyList<TrackedObject> Tracks => m_tracks;

        public event Action<TrackedObject> TrackConfirmed;
        public event Action<TrackedObject> TrackRemoved;

        public int ConfirmedCount
        {
            get
            {
                var n = 0;
                foreach (var t in m_tracks)
                {
                    if (t.State == TrackState.Confirmed)
                    {
                        n++;
                    }
                }

                return n;
            }
        }

        public void Reset()
        {
            foreach (var t in m_tracks)
            {
                TrackRemoved?.Invoke(t);
            }

            m_tracks.Clear();
            TrackedObject.ResetIds();
        }

        /// <summary>Single-category frame (Objectron path): only tracks of that category's group can miss.</summary>
        public void Process(
            ObjectCategory category,
            List<BoxObservation> observations,
            Func<TrackedObject, bool> isExpectedVisible,
            float now)
        {
            for (var i = 0; i < observations.Count; i++)
            {
                var o = observations[i];
                o.Category = category;
                if (o.YawPeriodDeg <= 0f)
                {
                    o.YawPeriodDeg = 360f;
                }

                observations[i] = o;
            }

            ProcessMulti(observations, isExpectedVisible, now, Categories.Get(category).Group);
        }

        /// <param name="observations">Observations of one camera frame (each carries its own category).</param>
        /// <param name="isExpectedVisible">True when a track should have been detected in this frame.</param>
        /// <param name="onlyGroup">Restrict miss counting to one group (null = every track can miss).</param>
        public void ProcessMulti(
            List<BoxObservation> observations,
            Func<TrackedObject, bool> isExpectedVisible,
            float now,
            CategoryGroup? onlyGroup = null)
        {
            var assigned = new HashSet<TrackedObject>();
            m_matchOf.Clear();
            m_pairs.Clear();
            for (var i = 0; i < observations.Count; i++)
            {
                m_matchOf.Add(null);
            }

            // 1. Candidate (observation, track) pairs inside the association gate.
            for (var i = 0; i < observations.Count; i++)
            {
                var obs = observations[i];
                var group = Categories.Get(obs.Category).Group;
                foreach (var track in m_tracks)
                {
                    if (track.Group != group)
                    {
                        continue;
                    }

                    var gate = Mathf.Max(track.AssociationGate(),
                        Mathf.Max(TrackedObject.GateFootprintShare * Mathf.Max(obs.Box.Size.x, obs.Box.Size.z), TrackedObject.GateMinRadius) +
                        TrackedObject.GateMargin);
                    var d = HorizontalDistance(track.Estimate.BottomCenter, obs.Box.BottomCenter);
                    // Depth boxes (yaw mod 90°) jump more between single views (unseen back, heading); also accept
                    // when either centre lies inside the other's footprint (field test: 138 new tracks, 70 merges).
                    var overlaps = obs.YawPeriodDeg > 0f && obs.YawPeriodDeg < 359f &&
                                   (InsideFootprint(obs.Box.BottomCenter, track.Estimate, FootprintMargin) ||
                                    InsideFootprint(track.Estimate.BottomCenter, obs.Box, FootprintMargin));
                    if (d < gate || overlaps)
                    {
                        m_pairs.Add(new Pair { Obs = i, Track = track, Distance = d, Quality = obs.Quality });
                    }
                }
            }

            // 2. One observation per track and frame. Nearest pairs first (2026-12-20: quality order let a strong
            // observation of one chair take its neighbour's track, and the neighbour's own observation started a
            // new one); the old order is kept behind the switch for comparison.
            if (AssignByDistance)
            {
                m_pairs.Sort((a, b) => a.Distance.CompareTo(b.Distance));
            }
            else
            {
                m_pairs.Sort((a, b) => a.Quality != b.Quality ? b.Quality.CompareTo(a.Quality) : a.Distance.CompareTo(b.Distance));
            }

            foreach (var p in m_pairs)
            {
                if (m_matchOf[p.Obs] != null || assigned.Contains(p.Track) || (!AssignByDistance && ObsTaken(p.Obs)))
                {
                    continue;
                }

                m_matchOf[p.Obs] = p.Track;
                assigned.Add(p.Track);
            }

            // 3. Update matched tracks; unmatched observations may start tracks (best quality first).
            m_order.Clear();
            for (var i = 0; i < observations.Count; i++)
            {
                m_order.Add(i);
            }

            m_order.Sort((a, b) => observations[b].Quality.CompareTo(observations[a].Quality));
            foreach (var index in m_order)
            {
                var obs = observations[index];
                var best = m_matchOf[index];
                if (best == null)
                {
                    var group = Categories.Get(obs.Category).Group;
                    var nearest = Nearest(group, obs.Box.BottomCenter, out var nearestDistance);
                    var taken = nearest != null && assigned.Contains(nearest);
                    var info = Categories.Get(obs.Category);
                    var oversize = Mathf.Max(obs.Box.Size.x, obs.Box.Size.z) > OversizeShare * info.LongSide.y;
                    // A second observation of an object already matched in this frame (a box on part of it, or a box
                    // over it and its neighbour): it overlaps that track's box, so it is not a new object.
                    var sameFrameDuplicate = SkipSameFrameDuplicates && taken &&
                                             (InsideFootprint(obs.Box.BottomCenter, nearest.Estimate, FootprintMargin) ||
                                              InsideFootprint(nearest.Estimate.BottomCenter, obs.Box, FootprintMargin) ||
                                              Overlap(obs.Box, nearest.Estimate) > DuplicateOverlap);
                    var partial = PartialNoBirth && (obs.Partial || oversize);
                    var weak = obs.Score < NewTrackMinScore;
                    if (m_tracks.Count >= MaxTracks || obs.Quality < NewTrackMinQuality || sameFrameDuplicate || partial || weak)
                    {
                        if (weak)
                        {
                            WeakSkippedBirths++;
                        }
                        else if (sameFrameDuplicate || partial)
                        {
                            SkippedBirths++;
                        }

                        continue;
                    }

                    best = new TrackedObject(obs.Category, now, obs.YawPeriodDeg > 0f ? obs.YawPeriodDeg : 360f);
                    m_tracks.Add(best);
                    Created++;
                    // Why no existing track took it: "taken" = the nearest track already has an observation from this
                    // frame, "gate" = the nearest free track is out of reach, "none" = nothing of this group nearby.
                    var why = nearest == null || nearestDistance > 2f ? "none" : taken ? "taken" : "gate";
                    Log.Info($"track_new id={best.Id} {obs.Category} {obs.Box} q={obs.Quality:F2} why={why}" +
                             (nearest != null ? $" near={nearest.Id} d={nearestDistance * 100f:F0}cm gate={nearest.AssociationGate() * 100f:F0}cm near_state={nearest.State}" : "") +
                             $" frame_obs={observations.Count}");
                    assigned.Add(best);
                }

                best.AddObservation(obs, Categories.Get(best.Category), now);
                MaybeConfirm(best, now);
            }

            foreach (var track in m_tracks)
            {
                if (assigned.Contains(track) || (onlyGroup.HasValue && track.Group != onlyGroup.Value))
                {
                    continue;
                }

                if (isExpectedVisible != null && isExpectedVisible(track))
                {
                    track.RegisterMiss(Categories.Get(track.Category), now);
                }
            }

            MergeDuplicates(now);
            Prune(now);
            OverlapResolver.Resolve(m_tracks);
        }

        private bool ObsTaken(int obs) => m_matchOf[obs] != null;

        private TrackedObject Nearest(CategoryGroup group, Vector3 p, out float distance)
        {
            TrackedObject nearest = null;
            distance = float.MaxValue;
            foreach (var t in m_tracks)
            {
                if (t.Group != group)
                {
                    continue;
                }

                var d = HorizontalDistance(t.Estimate.BottomCenter, p);
                if (d < distance)
                {
                    distance = d;
                    nearest = t;
                }
            }

            return nearest;
        }

        /// <summary>Overlap of two footprints as a share of the smaller one (8 × 8 samples).</summary>
        public static float Overlap(in UprightBox a, in UprightBox b)
        {
            var aSmaller = a.Size.x * a.Size.z <= b.Size.x * b.Size.z;
            var small = aSmaller ? a : b;
            var other = aSmaller ? b : a;
            var inside = 0;
            for (var i = 0; i < 8; i++)
            {
                for (var j = 0; j < 8; j++)
                {
                    var p = small.BottomCenter + small.Right * (((i + 0.5f) / 8f - 0.5f) * small.Size.x) +
                            small.Forward * (((j + 0.5f) / 8f - 0.5f) * small.Size.z);
                    if (InsideFootprint(p, other, 0f))
                    {
                        inside++;
                    }
                }
            }

            return inside / 64f;
        }

        private struct Pair
        {
            public int Obs;
            public TrackedObject Track;
            public float Distance;
            public float Quality;
        }

        private readonly List<Pair> m_pairs = new List<Pair>();
        private readonly List<TrackedObject> m_matchOf = new List<TrackedObject>();

        /// <summary>Association switches (2026-12-20 churn study; defaults are the measured best).</summary>
        public static bool AssignByDistance = true, SkipSameFrameDuplicates = true, PartialNoBirth = true;

        /// <summary>A detection scoring below this can still update a box it matches, but never starts a new one
        /// (menu: New boxes from). 0 = any detection the detector reports (previous).</summary>
        public static float NewTrackMinScore;
        /// <summary>Unmatched observation overlapping the footprint of a track matched in the same frame by more than this
        /// share (of the smaller footprint) is that object seen twice.</summary>
        private const float DuplicateOverlap = 0.30f;
        /// <summary>Observation wider or deeper than this × the category's largest long side covers two objects.</summary>
        private const float OversizeShare = 1.25f;
        /// <summary>Observations that did not start a track (same-frame duplicate, partial or oversize). Diagnostics.</summary>
        public int SkippedBirths;

        /// <summary>Births refused because the detection was weaker than NewTrackMinScore.</summary>
        public int WeakSkippedBirths;
        /// <summary>Tracks started since construction, including ones merged or removed in the same frame. Diagnostics.</summary>
        public int Created;

        private void MaybeConfirm(TrackedObject track, float now)
        {
            if (track.State == TrackState.Confirmed)
            {
                return;
            }

            // Evidence rule (old), or placement rule: the box sits on the accumulated depth points well enough
            // (expected IoU >= 0.40) after a few views. The evidence rule alone needs ~40-50 detections because its
            // consistency term shrinks only with sqrt(views); the placement rule confirms correct boxes 1-3 s sooner
            // with no more false boxes (Tools/annotation/confirm_rules.py on lobbylab + room_01).
            var byEvidence = track.Confidence >= ConfidenceModel.ConfirmThreshold && track.Hits >= ConfidenceModel.ConfirmMinHits;
            var byPlacement = !float.IsNaN(track.Placement) && track.Placement >= ConfidenceModel.ConfirmPlacement &&
                              track.Hits >= ConfidenceModel.ConfirmPlacementMinHits;
            if (byEvidence || byPlacement)
            {
                track.State = TrackState.Confirmed;
                track.ConfirmedTime = now;
                Log.Info($"track_confirmed id={track.Id} by={(byEvidence ? "evidence" : "placement")} {track.Category} {track.Estimate} " +
                         $"{track.ConfidenceDetail} P={track.Placement:F2} ±{track.UncertaintyCm:F1}cm");
                TrackConfirmed?.Invoke(track);
            }
        }

        private void MergeDuplicates(float now)
        {
            for (var i = 0; i < m_tracks.Count; i++)
            {
                for (var j = i + 1; j < m_tracks.Count; j++)
                {
                    var a = m_tracks[i];
                    var b = m_tracks[j];
                    if (a.Group != b.Group)
                    {
                        continue;
                    }

                    var d = HorizontalDistance(a.Estimate.BottomCenter, b.Estimate.BottomCenter);
                    var depthTracks = a.BasePeriod < 6f && b.BasePeriod < 6f;
                    var contained = depthTracks &&
                                    (InsideFootprint(a.Estimate.BottomCenter, b.Estimate, 0f) ||
                                     InsideFootprint(b.Estimate.BottomCenter, a.Estimate, 0f));
                    if (d > MergeGateShare * Mathf.Min(a.AssociationGate(), b.AssociationGate()) && !contained)
                    {
                        continue;
                    }

                    // Keep the confirmed / older track.
                    var keep = a.State == TrackState.Confirmed || (b.State != TrackState.Confirmed && a.Hits >= b.Hits) ? a : b;
                    var drop = keep == a ? b : a;
                    keep.MergeFrom(drop, Categories.Get(keep.Category), now);
                    m_tracks.Remove(drop);
                    Log.Info($"track_merged keep={keep.Id} drop={drop.Id}");
                    TrackRemoved?.Invoke(drop);
                    MaybeConfirm(keep, now);
                    return;
                }
            }
        }

        private void Prune(float now)
        {
            for (var i = m_tracks.Count - 1; i >= 0; i--)
            {
                var t = m_tracks[i];
                var remove = false;
                if (t.State == TrackState.Tentative)
                {
                    remove = now - t.LastSeenTime > TentativeTimeoutSec;
                }
                else
                {
                    if (t.Confidence < RemoveConfidence)
                    {
                        if (t.LowConfidenceSince < 0f)
                        {
                            t.LowConfidenceSince = now;
                        }

                        remove = now - t.LowConfidenceSince > LowConfidenceRemoveSec;
                    }
                    else
                    {
                        t.LowConfidenceSince = -1f;
                    }
                }

                if (remove)
                {
                    Log.Info($"track_removed id={t.Id} state={t.State} C={t.Confidence:F2} misses={t.Misses:F0}");
                    m_tracks.RemoveAt(i);
                    TrackRemoved?.Invoke(t);
                }
            }
        }

        /// <summary>Margin (m) around a footprint for association; small enough to keep chairs 45 cm apart separate.</summary>
        private const float FootprintMargin = 0.10f;

        /// <summary>Is <paramref name="p"/> (x,z) inside the box footprint grown by <paramref name="margin"/>?</summary>
        public static bool InsideFootprint(Vector3 p, in UprightBox box, float margin)
        {
            var d = p - box.BottomCenter;
            var lx = d.x * box.Right.x + d.z * box.Right.z;
            var lz = d.x * box.Forward.x + d.z * box.Forward.z;
            return Mathf.Abs(lx) <= 0.5f * box.Size.x + margin && Mathf.Abs(lz) <= 0.5f * box.Size.z + margin;
        }

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            var dx = a.x - b.x;
            var dz = a.z - b.z;
            return Mathf.Sqrt(dx * dx + dz * dz);
        }
    }
}
