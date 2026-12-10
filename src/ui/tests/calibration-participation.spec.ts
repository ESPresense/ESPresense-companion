import { expect, test, type Page, type WebSocketRoute } from '@playwright/test';
import { mockApi } from './mock-api';

const node = {
	id: 'receiver-1',
	name: 'Family Receiver',
	telemetry: { version: '1.0.0', ip: '192.168.1.5' },
	cpu: { value: 'esp32', name: 'ESP32' },
	flavor: { value: '', name: 'Standard', cpus: ['esp32'] },
	online: true,
	location: { x: 20, y: 20, z: 1 },
	floors: ['1'],
	nodes: {},
	sourceType: 'Config'
};

async function setup(page: Page, id = node.id, anchored = false, stubWebSocket = true) {
	await mockApi(page, { stubWebSocket, nodes: [node] });
	const encoded = encodeURIComponent(id);
	if (anchored) {
		await page.route('**/api/state/devices**', (route) => route.fulfill({ json: [{ id, name: 'Fridge Sensor', isAnchored: true, confidence: 100, nodes: {}, floor: { id: '1', name: 'Ground' }, room: { id: 'room-1', name: 'Office' }, location: { x: 30, y: 30, z: 1 }, lastSeen: new Date().toISOString(), timeout: 30000 }] }));
	}
	await page.route(`**/api/node/${encoded}`, (route) => route.fulfill({ json: { settings: { id, name: node.name }, details: [{ key: 'X', value: '20' }] } }));
	await page.route(/\/api\/device\//, (route) => {
		const path = new URL(route.request().url()).pathname;
		if (anchored && path === `/api/device/${encoded}/explain`) {
			return route.fulfill({
				json: {
					id,
					name: 'Fridge Sensor',
					anchored: true,
					location: { x: 30, y: 30, z: 1 },
					confidence: 100,
					nodes: [],
					scenarios: [],
					floors: [],
					room: { room: { id: 'room-1', name: 'Office' }, inside: true, distanceToEdge: 5, nearestOtherRoom: null, nearestOtherDistance: null, state: 'Office', previousState: null, stateChanged: null },
					uncertainty: null,
					hints: ['Anchored: the position comes from the anchor, so the locators do not run.']
				}
			});
		}
		if (path !== `/api/device/${encoded}`) return route.fulfill({ status: 204 });
		return route.fulfill({ json: { settings: { originalId: id, id, name: 'Fridge Sensor', 'rssi@1m': -65, ...(anchored ? { x: 30, y: 30, z: 1 } : {}) }, details: [] } });
	});
	return `/api/state/calibration/participation?id=${encoded}`;
}

test('a node can opt out and back in without changing its position or firmware settings', async ({ page }, testInfo) => {
	const path = await setup(page);
	let enabled = true;
	const changes: boolean[] = [];
	const firmwareWrites: string[] = [];
	page.on('request', (request) => {
		if (request.method() !== 'GET' && new URL(request.url()).pathname.startsWith('/api/node/')) firmwareWrites.push(request.url());
	});
	await page.route(`**${path}`, async (route) => {
		if (route.request().method() === 'PUT') {
			enabled = route.request().postDataJSON();
			changes.push(enabled);
		}
		await route.fulfill({ json: { id: node.id, enabled } });
	});
	await page.setViewportSize({ width: 1400, height: 900 });
	await page.goto(`/nodes/${node.id}`);
	const control = page.getByRole('checkbox', { name: 'Use for calibration' });
	await expect(control).toBeChecked();
	await control.uncheck();
	await expect(page.getByRole('status')).toContainText('Excluded from automatic calibration');
	await expect(page.getByRole('textbox', { name: 'X', exact: true })).toHaveValue('20');
	await page.screenshot({ path: testInfo.outputPath('node-calibration-excluded.png') });

	await page.reload();
	await expect(control).not.toBeChecked();
	await control.check();
	await expect(page.getByRole('status')).toContainText('Included in automatic calibration');
	expect(changes).toEqual([false, true]);
	expect(firmwareWrites).toEqual([]);
});

test('an anchored device keeps its anchor when excluded, and its ID stays encoded', async ({ page }, testInfo) => {
	const id = 'name:fridge/a%2Fb#c?d%e';
	const path = await setup(page, id, true);
	const requests: { path: string; method: string; body?: boolean }[] = [];
	const decodedIds: (string | null)[] = [];
	await page.route(/\/api\/state\/calibration\/participation(?:\?|$)/, async (route) => {
		const request = route.request();
		const url = new URL(request.url());
		decodedIds.push(url.searchParams.get('id'));
		requests.push({ path: url.pathname + url.search + url.hash, method: request.method(), ...(request.method() === 'PUT' ? { body: request.postDataJSON() } : {}) });
		await route.fulfill({ json: { id, enabled: request.method() === 'PUT' ? request.postDataJSON() : true } });
	});
	await page.setViewportSize({ width: 1400, height: 900 });
	await page.goto(`/devices/${encodeURIComponent(id)}`);
	const control = page.getByRole('checkbox', { name: 'Use for calibration' });
	await expect(control).toBeChecked();
	await control.uncheck();
	await expect(page.getByRole('status')).toContainText('Excluded from automatic calibration');
	await expect(page.getByText('Turning this off keeps it anchored and visible.', { exact: false })).toBeVisible();
	await expect(page.locator('svg text', { hasText: 'Fridge Sensor' })).toBeVisible();
	await page.screenshot({ path: testInfo.outputPath('anchored-device-calibration-excluded.png') });
	expect(requests).toEqual([
		{ path, method: 'GET' },
		{ path, method: 'PUT', body: false }
	]);
	expect(decodedIds).toEqual([id, id]);
});

test('a failed save restores the previous value and allows another attempt', async ({ page }) => {
	const path = await setup(page);
	let attempts = 0;
	await page.route(`**${path}`, async (route) => {
		if (route.request().method() === 'PUT' && ++attempts === 1) return route.fulfill({ status: 500, json: { error: 'Unable to save configuration.' } });
		await route.fulfill({ json: { id: node.id, enabled: route.request().method() === 'GET' } });
	});
	await page.goto(`/nodes/${node.id}`);
	const control = page.getByRole('checkbox', { name: 'Use for calibration' });
	await expect(control).toBeChecked();
	await control.click();
	await expect(page.getByRole('alert')).toHaveText('Unable to save configuration.');
	await expect(control).toBeChecked();
	await expect(control).toBeEnabled();
	await control.uncheck();
	await expect(page.getByRole('status')).toContainText('Excluded from automatic calibration');
	await expect(page.getByRole('alert')).toHaveCount(0);
	expect(attempts).toBe(2);
});

test('a failed initial load disables editing until retry succeeds', async ({ page }) => {
	const path = await setup(page);
	let attempts = 0;
	await page.route(`**${path}`, async (route) => {
		if (++attempts === 1) return route.fulfill({ status: 503, json: { error: 'Calibration setting unavailable.' } });
		await route.fulfill({ json: { id: node.id, enabled: false } });
	});
	await page.goto(`/nodes/${node.id}`);
	const control = page.getByRole('checkbox', { name: 'Use for calibration' });
	await expect(page.getByRole('alert')).toHaveText('Calibration setting unavailable.');
	await expect(control).toBeDisabled();
	await page.getByRole('button', { name: 'Retry', exact: true }).click();
	await expect(control).toBeEnabled();
	await expect(control).not.toBeChecked();
	await expect(page.getByRole('alert')).toHaveCount(0);
});

test('an unanchored device does not show a calibration participation control', async ({ page }) => {
	await setup(page, 'dev-1');
	await page.goto('/devices/dev-1');
	await expect(page.getByText('Test Device', { exact: true }).first()).toBeVisible();
	await expect(page.getByRole('checkbox', { name: 'Use for calibration' })).toHaveCount(0);
});

test('a configuration change from another client refreshes the open control', async ({ page }) => {
	const path = await setup(page, node.id, false, false);
	let socket: WebSocketRoute | undefined;
	await page.routeWebSocket('**/ws**', (connection) => (socket = connection));
	let enabled = true;
	let requests = 0;
	await page.route(`**${path}`, (route) => {
		requests++;
		return route.fulfill({ json: { id: node.id, enabled } });
	});
	await page.route('**/api/state/config', (route) =>
		route.fulfill({
			json: {
				timeout: 30000,
				awayTimeout: 300000,
				floors: [
					{
						id: '1',
						name: 'Ground',
						bounds: [
							[0, 0, 0],
							[100, 100, 3]
						],
						rooms: []
					}
				],
				devices: [],
				map: { flipX: false, flipY: false, wallThickness: 1 },
				optimization: { exclude: enabled ? [] : [node.id.toUpperCase()] }
			}
		})
	);
	await page.goto(`/nodes/${node.id}`);
	const control = page.getByRole('checkbox', { name: 'Use for calibration' });
	await expect(control).toBeChecked();
	await expect.poll(() => socket !== undefined).toBe(true);
	enabled = false;
	socket!.send(JSON.stringify({ type: 'configChanged', data: {} }));
	await expect(control).not.toBeChecked();
	await expect(page.getByRole('status')).toContainText('Excluded from automatic calibration');
	expect(requests).toBe(2);
});

test('the calibration matrix marks excluded transmitters and receivers while retaining their readings', async ({ page }) => {
	await mockApi(page, { stubWebSocket: true });
	await page.route('**/api/state/calibration', (route) =>
		route.fulfill({
			json: {
				matrix: {
					'Fridge Sensor': { 'Family Receiver': { distance: 4, mapDistance: 3, diff: 1, percent: 1 / 3 } },
					'Family Receiver': { 'Other Receiver': { distance: 5, mapDistance: 5, diff: 0, percent: 0 } }
				},
				anchored: ['Fridge Sensor'],
				excluded: ['Fridge Sensor', 'Family Receiver']
			}
		})
	);
	await page.goto('/calibration');
	await expect(page.getByLabel('Excluded from automatic calibration', { exact: true })).toHaveCount(3);
	await expect(page.getByRole('row', { name: /Tx: Fridge Sensor/ })).toContainText('33%');
	await expect(page.getByRole('row', { name: /Tx: Family Receiver/ })).toContainText('0%');
	await expect(page.getByRole('columnheader', { name: /Rx: Family Receiver/ })).toContainText('⊘');
});
