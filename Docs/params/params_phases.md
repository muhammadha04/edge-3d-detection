# Parameter changes by development phase

Generated with `python Tools/params_inventory.py --root <phase>/Runtime --compare <previous>/params.csv`. Cosmetic UI values left out.

## Hybrid mode + calibrated confidence (3543e8e)

| change | static? | parameter | value |
|---|---|---|---|
| NEW | STATIC | DepthBoxFitter.TopBandRows | `6` |
| NEW | STATIC | DepthBoxFitter.TopBandCols | `21` |
| NEW | STATIC | HybridFuser.ShapeAgreeDeg | `25f` |
| NEW | STATIC | HybridFuser.CentreGate | `0.20f` |
| NEW | STATIC | HybridFuser.YawWeight | `0f` |
| NEW | DYNAMIC | ConfidenceModel.UseCalibration | `(default)` |

## Ego-motion tracking (16b32fa)

| change | static? | parameter | value |
|---|---|---|---|
| NEW | DYNAMIC | AppSettings.EgoTracking | `true` |
| CHANGED (was 25f) | STATIC | HybridFuser.ShapeAgreeDeg | `35f` |
| CHANGED (was 0f) | STATIC | HybridFuser.YawWeight | `1f` |
| NEW | DYNAMIC | TrackedObject.EgoFusion | `(default)` |
| NEW | DYNAMIC | TrackedObject.SigmaAlong | `0.10f` |
| NEW | DYNAMIC | TrackedObject.SigmaLateral | `0.05f` |
| NEW | DYNAMIC | TrackedObject.HuberK | `2f` |
| NEW | DYNAMIC | TrackedObject.OutlierGate | `3f` |
| NEW | STATIC | TrackedObject.ViewBins | `12` |

## Placement confidence (347eed1)

| change | static? | parameter | value |
|---|---|---|---|
| NEW | STATIC | ChairPointMap.Voxel | `0.02f` |
| NEW | STATIC | ChairPointMap.Cell | `0.25f` |
| NEW | STATIC | PlacementConfidence.SmoothingSec | `1.3f` |
| NEW | STATIC | PlacementConfidence.NearMargin | `0.35f` |
| NEW | STATIC | PlacementConfidence.InsideMargin | `0.03f` |
| NEW | STATIC | PlacementConfidence.ShellMargin | `0.25f` |
| NEW | STATIC | PlacementConfidence.MinPoints | `30` |
| NEW | STATIC | PlacementConfidence.Base | `0.4484f` |
| NEW | STATIC | PlacementConfidence.InsideX | `table[25] 0.1869..0.8287` |
| NEW | STATIC | PlacementConfidence.InsideF | `table[25] -0.2895..0.0602` |
| NEW | STATIC | PlacementConfidence.CoverageX | `table[25] 0.4682..0.9853` |
| NEW | STATIC | PlacementConfidence.CoverageF | `table[25] -0.0545..0.0253` |
| NEW | STATIC | PlacementConfidence.CentreOffsetX | `table[25] 0.0277..0.4088` |
| NEW | STATIC | PlacementConfidence.CentreOffsetF | `table[25] -0.0571..0.0214` |
| NEW | STATIC | PlacementConfidence.TopGapX | `table[25] 0.0022..0.2513` |
| NEW | STATIC | PlacementConfidence.TopGapF | `table[25] -0.0221..0.0399` |
| NEW | STATIC | PlacementConfidence.ViewSpreadX | `table[25] 0..174.724` |
| NEW | STATIC | PlacementConfidence.ViewSpreadF | `table[25] -0.0621..0.0507` |
| NEW | STATIC | PlacementConfidence.DistanceX | `table[25] 1.2083..4.4081` |
| NEW | STATIC | PlacementConfidence.DistanceF | `table[25] -0.015..0.0211` |
| NEW | STATIC | PlacementConfidence.HitsX | `table[25] 0.6931..5.2983` |
| NEW | STATIC | PlacementConfidence.HitsF | `table[25] -0.0966..0.0417` |
| NEW | STATIC | PlacementConfidence.UncertaintyX | `table[25] 3.0672..10.7393` |
| NEW | STATIC | PlacementConfidence.UncertaintyF | `table[25] -0.0488..0.0417` |

## Lag fix, presence check, placement confirmation, seat classes (off) (not committed yet)

| change | static? | parameter | value |
|---|---|---|---|
| NEW | DYNAMIC | YoloDecode.SeatAsChairMinScore | `float.PositiveInfinity` |
| NEW | STATIC | ConfidenceModel.ConfirmPlacement | `0.40f` |
| NEW | STATIC | ConfidenceModel.ConfirmPlacementMinHits | `6` |
| NEW | STATIC | PlacementConfidence.MaxSamples | `1500` |
| NEW | STATIC | PlacementConfidence.MinIntervalSec | `0.25f` |
| NEW | STATIC | PlacementConfidence.MaxTracksPerCall | `3` |
| NEW | STATIC | PlacementConfidence.PresenceRayHeights | `{ 0.5f, 0.3f, 0.7f }` |

## Inline numbers promoted to named constants (2026-12-08, not committed yet)

230 NEW, 0 CHANGED, 0 REMOVED: the 178 existing parameters kept their values, and every new constant holds the
number that used to be written inline (offline replays of lobbylab ego/standard and the hybrid room are
byte-identical before and after). Pipeline inline candidates: 102 → 0.

| class | new named constants |
|---|---|
| DepthBoxFitter (+ FloorEstimator) | 63 (+14) |
| ConfidenceModel | 40 |
| HybridFuser | 25 |
| TrackedObject / ObjectTracker | 24 / 2 |
| Detect3DApp (pipeline part) | 16 |
| BoxSolver | 12 |
| PlacementConfidence / ChairPointMap | 12 / 2 |
| SupportPlaneEstimator | 10 |
| BackrestEstimator | 5 |
| CameraModel, YoloDecode, YoloDetector, ObjectronDetector (+ LayoutVoter) | 1 each |

Full list with values and meanings: `params.csv` (column `change` = NEW).
