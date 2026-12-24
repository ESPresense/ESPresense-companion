import type { Page } from '@playwright/test';
import type { FirmwareManifest, Release } from '../src/lib/types';

type MockApiOptions = {
	// If your UI opens a WebSocket on load, stub it to stay fully offline.
	stubWebSocket?: boolean;
	nodes?: any[];
	firmwareTypes?: FirmwareManifest;
	releases?: Release[];
	map?: { flipX?: boolean; flipY?: boolean };
	history?: { enabled: boolean; expireAfter?: string; expireAfterTimeSpan?: string };
	/** Replaces the demo floor plan. */
	floors?: any[];
	/** Replaces the demo devices. */
	devices?: any[];
};

/**
 * Installs deterministic mock API routes on a Playwright Page and optionally stubs WebSocket in the page context.
 *
 * Installs handlers for:
 * - API state config endpoint returns a demo configuration object
 * - API state devices endpoint returns a demo devices array
 * - API state nodes endpoint returns provided mock nodes (defaults to [])
 * - API state calibration endpoint returns { matrix: {} }
 * - any other API state paths return []
 * Also registers API devices endpoint returns [], optional firmware types, and optional release data.
 *
 * When `options.stubWebSocket` is true, a lightweight MockWebSocket implementation replaces window.WebSocket in the browser,
 * which opens immediately, no-ops on send, and fires close when closed — useful to keep the app's websocket logic inactive during tests.
 *
 * Note: This function mutates the provided Playwright Page by adding route handlers and/or an initialization script.
 *
 * @param options - Optional behavior flags. Recognized property:
 *   - stubWebSocket: when true, injects a MockWebSocket into the page to prevent real WebSocket activity.
 */
export async function mockApi(page: Page, options: MockApiOptions = {}) {
	// Demo data used across routes
	const demoConfig = {
		timeout: 30000,
		awayTimeout: 300000,
		floors: [
			{
				id: '1',
				name: 'Ground',
				bounds: [
					[0, 0, 0],
					[100, 100, 0]
				],
				rooms: [
					{
						id: 'room-1',
						name: 'Office',
						points: [
							[10, 10],
							[45, 10],
							[45, 45],
							[10, 45]
						]
					},
					{
						id: 'room-2',
						name: 'Lab',
						points: [
							[55, 10],
							[90, 10],
							[90, 45],
							[55, 45]
						]
					},
					{
						id: 'room-3',
						name: 'Hall',
						points: [
							[10, 55],
							[90, 55],
							[90, 90],
							[10, 90]
						]
					}
				]
			}
		],
		...(options.floors ? { floors: options.floors } : {}),
		devices: [],
		gps: null,
		map: { flipX: false, flipY: false, wallThickness: 1, wallOpacity: 0.35, wallColor: '#64748b', ...options.map },
		history: { enabled: false, expireAfter: '24h', expireAfterTimeSpan: '1.00:00:00', ...options.history }
	};

	const defaultDevices = [
		{
			id: 'dev-1',
			name: 'Test Device',
			nodes: {},
			room: { id: 'room-1', name: 'Office' },
			floor: { id: '1', name: 'Ground' },
			location: { x: 30, y: 30, z: 1 },
			confidence: 3,
			scale: 1,
			fixes: 1,
			timeout: 30000,
			lastSeen: new Date().toISOString()
		}
	];

	const demoDevices = options.devices ?? defaultDevices;
	const demoNodes = options.nodes ?? [];
	const demoFirmwareTypes = options.firmwareTypes;
	const demoReleases = options.releases;

	if (demoReleases) {
		await page.route('https://espresense.com/releases/list', (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(demoReleases) }));
	}

	if (demoFirmwareTypes) {
		await page.route('**/api/firmware/types', (route) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(demoFirmwareTypes) }));
	}

	const defaultSettingsResponse = {
		settings: {
			id: 'mock-node',
			name: 'Mock Node',
			updating: { autoUpdate: null, prerelease: null },
			scanning: { forgetAfterMs: null },
			counting: { idPrefixes: null, minDistance: null, maxDistance: null, minMs: null },
			filtering: { includeIds: null, excludeIds: null, maxDistance: null, skipDistance: null, skipMs: null },
			calibration: { absorption: null, rxRefRssi: null, rxOffsetRssi: null, txRefRssi: null }
		},
		details: []
	};

	await page.route('**/api/node/*', (route) => {
		const method = route.request().method();
		const url = route.request().url();
		let pathname: string;

		try {
			pathname = new URL(url, 'http://localhost:4173').pathname;
		} catch {
			pathname = url;
		}

		if (pathname.endsWith('/update') || pathname.endsWith('/restart')) {
			return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
		}

		if (method === 'PUT') {
			return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(defaultSettingsResponse) });
		}

		return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(defaultSettingsResponse) });
	});

	// HTTP API mocks via a single catch-all route so querystrings are covered
	await page.route('**/api/state/**', (route) => {
		const request = route.request();
		const requestUrl = request.url();

		// Be resilient to relative URLs by providing a base.
		let pathname: string;
		try {
			pathname = new URL(requestUrl, 'http://localhost:4173').pathname;
		} catch {
			pathname = requestUrl; // Fallback, still allow includes/endsWith checks
		}

		const respond = (data: unknown) => route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(data) });

		if (pathname.endsWith('/api/state/config')) return respond(demoConfig);
		if (pathname.endsWith('/api/state/devices')) return respond(demoDevices);
		if (pathname.endsWith('/api/state/nodes')) return respond(demoNodes);
		if (pathname.endsWith('/api/state/calibration')) return respond({ matrix: {} });
		return respond([]);
	});

	// Other APIs the app may poll occasionally
	await page.route('**/api/devices', (route) => route.fulfill({ status: 200, contentType: 'application/json', body: '[]' }));

	// Optionally silence any WebSocket usage in the app
	if (options.stubWebSocket) {
		await page.addInitScript(() => {
			class MockWebSocket {
				readyState = 1; // OPEN
				onopen: ((ev: any) => void) | null = null;
				onmessage: ((ev: any) => void) | null = null;
				onclose: ((ev: any) => void) | null = null;
				onerror: ((ev: any) => void) | null = null;
				constructor() {
					setTimeout(() => this.onopen?.({}), 0);
				}
				send() {}
				close() {
					this.onclose?.({});
				}
				addEventListener(type: string, cb: any) {
					if (type === 'open') this.onopen = cb;
					if (type === 'message') this.onmessage = cb;
					if (type === 'close') this.onclose = cb;
					if (type === 'error') this.onerror = cb;
				}
				removeEventListener() {}
			}
			// @ts-expect-error override in browser context
			window.WebSocket = MockWebSocket;
		});
	}
}
