import { describe, expect, it } from 'vitest';
import { scaleLinear } from 'd3';
import { makeSquareBounds } from './mapBounds';

// Map.svelte gives both axes the pixel range [0, Math.min(height, width)], so with a square domain
// one metre must cost the same pixels on each axis. Reproduce that with d3-scale, as the bug report did.
const pixels = 800;

function scaleRatio(bounds: number[][]): number {
	const square = makeSquareBounds(bounds);
	const x = scaleLinear().domain([square[0][0], square[1][0]]).range([0, pixels]);
	const y = scaleLinear().domain([square[0][1], square[1][1]]).range([0, pixels]);
	return (x(1) - x(0)) / (y(1) - y(0));
}

const cases: { name: string; bounds: number[][] }[] = [
	{
		name: "reporter's floor (unequal minimums)",
		bounds: [
			[-0.5, 7.4, 0],
			[18.5, 34.6, 2.8]
		]
	},
	{
		name: '10x10 square moved +5 m on Y alone',
		bounds: [
			[0, 5, 0],
			[10, 15, 3]
		]
	},
	{
		name: 'equal minimums at the origin',
		bounds: [
			[0, 0, 0],
			[10, 10, 3]
		]
	},
	{
		name: 'equal non-zero minimums',
		bounds: [
			[3, 3, 0],
			[13, 20, 3]
		]
	},
	{
		name: 'negative minimums',
		bounds: [
			[-10, -5, 0],
			[5, 10, 3]
		]
	},
	{
		name: 'floor entirely in negative coordinates',
		bounds: [
			[-20, -30, 0],
			[-5, -10, 3]
		]
	},
	{
		name: 'wider than tall',
		bounds: [
			[0, 0, 0],
			[30, 10, 3]
		]
	},
	{
		name: 'taller than wide, shifted on both axes',
		bounds: [
			[2, 1, 0],
			[12, 40, 3]
		]
	},
	{
		name: 'min x greater than min y',
		bounds: [
			[5, 0, 0],
			[10, 20, 3]
		]
	}
];

describe('makeSquareBounds', () => {
	for (const { name, bounds } of cases) {
		it(`draws 1:1 for ${name}`, () => {
			expect(scaleRatio(bounds)).toBeCloseTo(1, 10);
		});
	}

	it('keeps the whole floor inside the domain', () => {
		for (const { bounds } of cases) {
			const square = makeSquareBounds(bounds);
			expect(square[1][0]).toBeGreaterThanOrEqual(bounds[1][0]);
			expect(square[1][1]).toBeGreaterThanOrEqual(bounds[1][1]);
		}
	});

	it('anchors the domain at the minimums and passes z through', () => {
		const bounds = [
			[-0.5, 7.5, 1],
			[18.5, 34.5, 2.8]
		];
		expect(makeSquareBounds(bounds)).toEqual([
			[-0.5, 7.5, 1],
			[26.5, 34.5, 2.8]
		]);
	});

	it("regression: the reporter's floor was ~0.775 with the largest-maximum formula", () => {
		const bounds = [
			[-0.5, 7.4, 0],
			[18.5, 34.6, 2.8]
		];
		const maxDim = Math.max(bounds[1][0], bounds[1][1]);
		const oldRatio = (maxDim - bounds[0][1]) / (maxDim - bounds[0][0]);
		expect(oldRatio).toBeCloseTo(0.775, 3);
		expect(scaleRatio(bounds)).toBeCloseTo(1, 10);
	});
});
