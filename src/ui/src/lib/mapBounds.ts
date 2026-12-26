/**
 * The square domain the 2D map draws in. Both axes get the same pixel range, so they must also get
 * the same extent in metres or the two scales differ and rooms stretch (circles become ellipses).
 * Take the largest extent, anchored at the minimums, so the whole floor stays inside the domain.
 * Using the largest maximum instead breaks whenever min x and min y differ.
 */
export function makeSquareBounds(bounds: number[][]): number[][] {
	const size = Math.max(bounds[1][0] - bounds[0][0], bounds[1][1] - bounds[0][1]);
	return [
		[bounds[0][0], bounds[0][1], bounds[0][2]],
		[bounds[0][0] + size, bounds[0][1] + size, bounds[1][2]]
	];
}
