import { expect, test, type Page } from '@playwright/test';
import { mockApi } from './mock-api';

const node = (over: Record<string, unknown>) => ({
	id: 'office',
	name: 'Office',
	online: true,
	sourceType: 'Config',
	telemetry: { version: '4.0.0', ip: '192.0.2.10' },
	location: { x: 1, y: 2, z: 0.5 },
	floors: ['1'],
	nodes: {},
	...over
});

/** Records every write under /api/node/ that mock-api's single-segment route does not see. */
async function recordConfigWrites(page: Page, entry: Record<string, unknown>) {
	const writes: { method: string; path: string; body: any }[] = [];
	await page.route('**/api/node/**', async (route) => {
		const request = route.request();
		const path = new URL(request.url()).pathname.replace(/^.*\/api\/node\//, '');
		if (request.method() === 'GET' && path.endsWith('/config')) return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify(entry) });
		if (request.method() === 'GET') return route.fallback();
		writes.push({ method: request.method(), path, body: request.postData() ? request.postDataJSON() : null });
		return route.fulfill({ status: request.method() === 'DELETE' ? 204 : 200, contentType: 'application/json', body: request.method() === 'DELETE' ? '' : '{}' });
	});
	return writes;
}

test.describe('Node editor', () => {
	test('edits a configured node and saves only its config.yaml entry', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true, nodes: [node({})] });
		const writes = await recordConfigWrites(page, { id: 'office', name: 'Office', point: [1, 2, 0.5], floors: ['1'], stationary: true, calibrate: true, antenna: 'pcb_ifa' });

		await page.goto('/nodes');
		await page.getByRole('button', { name: 'Edit node' }).click();

		const yaml = page.getByRole('region', { name: 'config.yaml' });
		await expect(yaml.getByLabel('Name', { exact: true })).toHaveValue('Office');
		await expect(yaml.getByLabel('Ground')).toBeChecked();
		await expect(page.getByRole('region', { name: 'Node settings' })).toBeVisible();

		await yaml.getByLabel('Z (meters)').fill('1.25');
		await yaml.getByLabel('Use for calibration').uncheck();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect.poll(() => writes.length).toBe(1);
		expect(writes[0]).toEqual({
			method: 'PUT',
			path: 'office/config',
			body: { id: 'office', name: 'Office', point: [1, 2, 1.25], floors: ['1'], stationary: true, calibrate: false, antenna: 'pcb_ifa' }
		});
	});

	test('adds a node, after refusing half a position', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true, nodes: [] });
		const writes = await recordConfigWrites(page, {});

		await page.goto('/nodes');
		await page.getByRole('button', { name: 'Add node' }).click();
		await expect(page.getByRole('region', { name: 'Node settings' })).toHaveCount(0);

		const yaml = page.getByRole('region', { name: 'config.yaml' });
		await yaml.getByLabel('Name', { exact: true }).fill('Front Porch');
		await yaml.getByLabel('X (meters)').fill('3');
		await page.getByRole('button', { name: 'Save' }).click();
		await expect(page.getByText('A position needs X, Y and Z')).toBeVisible();
		expect(writes).toHaveLength(0);

		await yaml.getByLabel('Y (meters)').fill('4');
		await yaml.getByLabel('Z (meters)').fill('1');
		await yaml.getByLabel('Stationary').uncheck();
		await expect(yaml.getByLabel('All floors')).toBeChecked();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect.poll(() => writes.length).toBe(1);
		expect(writes[0]).toEqual({
			method: 'POST',
			path: 'config',
			body: { id: null, name: 'Front Porch', point: [3, 4, 1], floors: null, stationary: false, calibrate: true }
		});
	});

	test('no floors is saved as an empty list, not as the every-floor default', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true, nodes: [node({})] });
		const writes = await recordConfigWrites(page, { id: 'office', name: 'Office', point: [1, 2, 0.5], floors: null, stationary: true, calibrate: true });

		await page.goto('/nodes');
		await page.getByRole('button', { name: 'Edit node' }).click();
		const yaml = page.getByRole('region', { name: 'config.yaml' });
		await expect(yaml.getByLabel('Ground')).toBeHidden();

		await yaml.getByLabel('All floors').uncheck();
		await expect(yaml.getByLabel('Ground')).toBeChecked();
		await yaml.getByLabel('Ground').uncheck();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect.poll(() => writes.length).toBe(1);
		expect(writes[0].body.floors).toEqual([]);
	});

	test('deleting an offline configured node also removes it from config.yaml', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true, nodes: [node({ online: false })] });
		const writes = await recordConfigWrites(page, {});

		await page.goto('/nodes');
		await page.getByRole('button', { name: 'Delete node' }).click();
		await expect(page.getByText('This also removes it from config.yaml.')).toBeVisible();
		await page.getByRole('button', { name: 'Confirm' }).click();

		await expect.poll(() => writes.map((w) => `${w.method} ${w.path}`)).toEqual(['DELETE office/config', 'DELETE office']);
	});
});

test.describe('Anchored device', () => {
	test('Use for calibration sits under Anchored device and saves with the rest', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true });
		const settings = { originalId: 'dev-1', id: 'dev-1', name: 'Fridge Sensor', 'rssi@1m': -60, x: 2, y: 3, z: 1 };
		const saved: any[] = [];
		await page.route('**/api/device/*', async (route) => {
			if (route.request().method() === 'PUT') {
				saved.push(route.request().postDataJSON());
				return route.fulfill({ status: 200, contentType: 'application/json', body: '{}' });
			}
			return route.fulfill({ status: 200, contentType: 'application/json', body: JSON.stringify({ settings, details: [] }) });
		});

		await page.goto('/devices');
		await page.getByRole('button', { name: /edit/i }).first().click();

		await expect(page.getByLabel('Anchored device')).toBeChecked();
		const use = page.getByLabel('Use for calibration');
		await expect(use).toBeChecked();
		await use.uncheck();
		await page.getByRole('button', { name: 'Save' }).click();

		await expect.poll(() => saved.length).toBe(1);
		expect(saved[0]).toMatchObject({ x: 2, y: 3, z: 1, calibrate: false });

		// Not anchored: there is nothing to use, so the control goes away.
		await page.getByRole('button', { name: /edit/i }).first().click();
		await page.getByLabel('Anchored device').uncheck();
		await expect(page.getByLabel('Use for calibration')).toHaveCount(0);
	});
});
