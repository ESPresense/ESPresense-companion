import { expect, test } from '@playwright/test';
import { mockApi } from './mock-api';

test('shows directional calibration and retains nodes with duplicate display names', async ({ page }, testInfo) => {
	await mockApi(page, { stubWebSocket: true });
	await page.route('**/api/state/calibration', (route) =>
		route.fulfill({
			status: 200,
			contentType: 'application/json',
			body: JSON.stringify({
				matrix: {},
				nodes: {
					kitchen: { name: 'Kitchen', antenna: 'pcb_ifa', azimuth: 90, elevation: 15, absorption: 3, rxOffsetRssi: 0, txRefRssi: -59 },
					spare: { name: 'Kitchen', antenna: 'pcb_ifa', azimuth: null, elevation: null }
				}
			})
		})
	);
	await page.goto('/calibration');
	await page.getByText('Node calibration settings', { exact: true }).click();
	const table = page.getByRole('table').filter({ hasText: 'Azimuth' });
	await expect(table.getByRole('row')).toHaveCount(3);
	await expect(table).toContainText('90°');
	await expect(table).toContainText('15°');
	await expect(table).toContainText('Uncalibrated');
	await page.screenshot({ path: testInfo.outputPath('directional-calibration.png'), fullPage: true });
});
