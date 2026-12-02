/**
 * Where the picture sits on a tall screen (an unfolded Galaxy Fold, a phone held upright).
 *
 * A wide movie on a near-square or tall screen leaves empty space above and below it. The viewer can move the
 * picture to the top, middle or bottom (or drag it), and the controls then fill the free space. Half-folded like
 * a small laptop, the picture goes on the top half and the controls on the bottom half. "Fill" zooms the picture
 * to cover the whole screen, cutting off its sides.
 */

export type Place = 'top' | 'middle' | 'bottom';

export interface VideoBox {
  /** The picture's box, in CSS px from the top of the player. */
  top: number;
  height: number;
  /** True when the controls sit in the free space instead of over the picture. */
  docked: boolean;
  dockTop: number;
  dockHeight: number;
  /** Free space a drag can move the picture through (0 when it can't move). */
  free: number;
  cover: boolean;
}

/** Below this much free space, moving the picture isn't worth it (an ordinary landscape screen). */
export const MIN_FREE = 140;

export function videoBox(
  width: number,
  height: number,
  aspect: number,
  place: Place,
  opts: { fill?: boolean; fold?: number | null; drag?: number | null } = {},
): VideoBox | null {
  if (!(width > 0 && height > 0)) return null;
  const a = aspect > 0.2 && aspect < 5 ? aspect : 16 / 9;

  if (opts.fill) return { top: 0, height, docked: false, dockTop: 0, dockHeight: 0, free: 0, cover: true };

  // Half-folded: the crease splits the screen; picture on the top half, controls on the bottom half.
  const fold = opts.fold;
  if (fold && fold > 100 && fold < height - 100) {
    const h = Math.min(fold, width / a);
    return { top: Math.round((fold - h) / 2), height: Math.round(h), docked: true, dockTop: fold, dockHeight: height - fold, free: 0, cover: false };
  }

  const h = Math.round(Math.min(height, width / a));
  const free = height - h;
  if (free < MIN_FREE) return null;

  const dragging = opts.drag != null;
  const top = dragging ? clamp(opts.drag!, 0, free) : place === 'top' ? 0 : place === 'bottom' ? free : free / 2;
  const docked = !dragging && place !== 'middle';
  return {
    top: Math.round(top),
    height: h,
    docked,
    dockTop: docked && place === 'top' ? h : 0,
    dockHeight: docked ? free : 0,
    free,
    cover: false,
  };
}

/** Where a dragged picture lands: the closest of top, middle and bottom. */
export function nearestPlace(top: number, free: number): Place {
  if (free <= 0) return 'middle';
  const f = top / free;
  return f < 0.25 ? 'top' : f > 0.75 ? 'bottom' : 'middle';
}

export function parsePlace(s: string | null | undefined): Place {
  return s === 'top' || s === 'bottom' ? s : 'middle';
}

function clamp(x: number, lo: number, hi: number) {
  return Math.max(lo, Math.min(hi, x));
}
