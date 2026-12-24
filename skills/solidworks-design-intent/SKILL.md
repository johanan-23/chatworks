---
name: solidworks-design-intent
description: Plan editable SOLIDWORKS features, constrain sketches, choose mirrors or patterns, and safely change existing models.
---

# Editable models

## layout

Identify interfaces, independent dimensions and what must stay constant. Example: for a centered bracket, anchor the base to the origin and extrude mid-plane. Use the center plane for symmetric ribs. Locate mounting holes from the functional datum. Keep an optional pocket independent of ribs so suppressing one leaves the other intact. Name new drivers before linking them. Finish cosmetic edge treatments last.

## sketches

Use a simple closed profile per independent operation. Apply geometric relations before dimensions. Rectangles and circles already attempt size dimensions. Check before duplicating them. Locate centers too. A point at (0,0) may still move. Use construction geometry for symmetry. Check `sketch_status` before closing. If underdefined, constrain remaining motion. If overdefined, undo the conflicting addition. Never claim full definition without evidence.

## repeats

Mirror handed pairs about a stable plane. For a grid, pattern one hole in two directions. For N equally spaced holes on a bolt circle, use one seed at half the pitch diameter and `circular_pattern` over 360 degrees, count N. For a row with fixed center margins M across width W, link pitch to (W - 2*M)/(N - 1) for N > 1. For fixed pitch, let the margin vary. Check clearances and instance count.

## edits

Check configuration and existing errors. Trace `feature_dependencies` from target to affected children. Check absorbed sketches with `list_dimensions` and shared drivers with `list_equations`. To resize all repeated holes, edit the seed diameter. For spacing, edit the pattern. Confirm scope before changing a shared seed for one instance. Compare actual values, rebuild errors and unchanged interfaces. On failure undo the change before trying another approach.

## assemblies

Fix one base component. Mate to stable functional faces, axes or planes. Preserve intended motion and avoid redundant mates or circular in-context references. After changing an interface, check dependent mates, clearances and `check_interference`. Report the configuration tested.
