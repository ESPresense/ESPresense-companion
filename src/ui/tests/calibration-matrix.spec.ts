import { expect, test } from '@playwright/test';
import { mockApi } from './mock-api';

test.describe('Calibration Matrix Anchored Devices', () => {
	test('labels current and best-seen live distance metrics', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true });
		await page.route('**/api/state/calibration', (route) => {
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					matrix: {},
					rmse: 1.2344,
					r: 0.7654,
					bestRMSE: 0.9874,
					bestR: 0.8764,
					optimizerState: {
						optimizers: 'Test',
						phase: 'Waiting',
						message: 'Waiting',
						snapshotCount: 3,
						measurementCount: 30,
						trainingSamples: 20,
						validationSamples: 10
					}
				})
			});
		});

		await page.goto('/calibration');
		await expect(page.getByText('Current RMSE (m)', { exact: true })).toBeVisible();
		await expect(page.getByText('Current R', { exact: true })).toBeVisible();
		await expect(page.getByText('Best Seen RMSE (m)', { exact: true })).toBeVisible();
		await expect(page.getByText('Best Seen R', { exact: true })).toBeVisible();
		await expect(page.getByText('1.234', { exact: true })).toBeVisible();
		await expect(page.getByText('0.765', { exact: true })).toBeVisible();
		await expect(page.getByText('0.987', { exact: true })).toBeVisible();
		await expect(page.getByText('0.876', { exact: true })).toBeVisible();
	});

	test('shows how the current calibration and each proposal fit the anchors', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true });
		await page.route('**/api/state/calibration', (route) =>
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					matrix: {},
					optimizerState: {
						optimizers: 'Test',
						phase: 'Waiting',
						message: 'Waiting',
						snapshotCount: 3,
						measurementCount: 30,
						trainingSamples: 20,
						validationSamples: 10,
						lastRunAt: '2026-11-14T19:00:00Z'
					}
				})
			})
		);
		await page.route('**/api/optimizer/last-cycle', (route) =>
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					at: '2026-11-14T19:00:00Z',
					dryRun: false,
					outcome: 'Applied',
					baselineAnchors: { anchors: 3, readings: 35, rms: 4.3955 },
					proposals: [{ optimizer: 'Per Node Absorption Rx Tx Adj', decision: 'Selected', applied: true, anchors: { anchors: 3, readings: 35, rms: 4.2396, better: 2, worse: 1 } }]
				})
			})
		);

		await page.goto('/calibration');
		const fit = page.getByTestId('anchor-fit');
		await expect(fit.getByText('Fit to anchors', { exact: true })).toBeVisible();
		await expect(fit.getByRole('row', { name: /Current/ })).toContainText('4.40');
		const proposal = fit.getByRole('row', { name: /Per Node Absorption/ });
		await expect(proposal).toContainText('(applied)');
		await expect(proposal).toContainText('4.24');
		await expect(proposal).toContainText('better on 2, worse on 1');
	});

	test('shows nothing about anchors before the first cycle', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true });
		let asked = false;
		await page.route('**/api/optimizer/last-cycle', (route) => {
			asked = true;
			return route.fulfill({ status: 404, contentType: 'application/json', body: JSON.stringify({ ok: false, error: 'No optimization cycle has run since start-up.' }) });
		});
		await page.route('**/api/state/calibration', (route) =>
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					matrix: {},
					optimizerState: { optimizers: 'Test', phase: 'Collecting', message: 'Collecting samples', snapshotCount: 1, measurementCount: 10, trainingSamples: 0, validationSamples: 0 }
				})
			})
		);

		await page.goto('/calibration');
		await expect(page.getByText('Collecting samples', { exact: true })).toBeVisible();
		await expect.poll(() => asked).toBe(true);
		await expect(page.getByTestId('anchor-fit')).toHaveCount(0);
	});

	test('refreshes calibration without overlapping requests', async ({ page }) => {
		let requestCount = 0;
		let activeRequests = 0;
		let maxActiveRequests = 0;

		await mockApi(page, { stubWebSocket: true });
		await page.route('**/api/state/calibration', async (route) => {
			requestCount++;
			activeRequests++;
			maxActiveRequests = Math.max(maxActiveRequests, activeRequests);
			await new Promise((resolve) => setTimeout(resolve, 1250));

			const phase = requestCount === 1 ? 'Collecting' : 'Waiting';
			await route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					matrix: {},
					optimizerState: {
						optimizers: 'Test',
						phase,
						message: `${phase} samples`,
						snapshotCount: requestCount,
						measurementCount: requestCount,
						trainingSamples: 0,
						validationSamples: 0
					}
				})
			});
			activeRequests--;
		});

		await page.goto('/calibration');
		await expect(page.getByText('Collecting', { exact: true })).toBeVisible();
		await expect(page.getByText('Waiting', { exact: true })).toBeVisible({ timeout: 8000 });
		expect(requestCount).toBeGreaterThanOrEqual(2);
		expect(maxActiveRequests).toBe(1);
	});

	test('uses the page scroller instead of clipping the matrix', async ({ page }) => {
		await mockApi(page, { stubWebSocket: true });
		await page.route('**/api/state/calibration', (route) => {
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify({
					matrix: Object.fromEntries(
						Array.from({ length: 30 }, (_, index) => [
							`Transmitter ${index}`,
							{
								Receiver: {
									distance: 5,
									rssi: -70,
									mapDistance: 4.5,
									diff: 0.5,
									percent: 0.1
								}
							}
						])
					)
				})
			});
		});

		await page.goto('/calibration');
		const content = page.getByTestId('calibration-content');
		await expect(content.locator('tbody tr')).toHaveCount(30);
		expect(await content.evaluate((element) => getComputedStyle(element).overflowY)).toBe('visible');
		expect(
			await content.evaluate((element) => {
				let ancestor = element.parentElement;
				while (ancestor && !['auto', 'scroll'].includes(getComputedStyle(ancestor).overflowY)) {
					ancestor = ancestor.parentElement;
				}
				return !!ancestor && ancestor.scrollHeight > ancestor.clientHeight;
			})
		).toBe(true);
	});

	test('excludes empty receiver columns for anchored devices', async ({ page }) => {
		// Mock calibration data with anchored devices
		const calibrationData = {
			matrix: {
				// Regular node with receiver data
				'Regular Node': {
					'Receiver Node': {
						distance: 5.0,
						rssi: -70,
						mapDistance: 4.5,
						diff: 0.5,
						percent: 0.111,
						rx_offset_rssi: -10,
						absorption: 0.1
					}
				},
				// Anchored device as transmitter with receiver data
				'Test Anchor': {
					'Receiver Node': {
						distance: 4.1,
						rssi: -65,
						mapDistance: 4.0,
						diff: 0.1,
						percent: 0.025,
						rx_offset_rssi: -10,
						absorption: 0.1
					}
				},
				// Regular transmitter that would show anchored device as receiver (empty)
				'TX Node': {
					'Anchored Device': {
						// This would be empty/null in real data, but let's test with empty object
					}
				}
			},
			rmse: 0.123,
			r: 0.95
		};

		await mockApi(page, { stubWebSocket: true });

		// Override the calibration endpoint with our test data
		await page.route('**/api/state/calibration', (route) => {
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify(calibrationData)
			});
		});

		await page.goto('/calibration');

		// Wait for the calibration matrix to load
		await expect(page.locator('table tbody tr').first()).toBeVisible();

		// Get all column headers
		const columnHeaders = await page.$$eval(
			'table thead th',
			(headers) => headers.slice(1).map((header) => header.textContent?.trim()) // Skip first "Name" column
		);

		// Should include "Receiver Node" since it has actual data
		expect(columnHeaders).toContain('Rx: Receiver Node');

		// Should NOT include "Anchored Device" since it has no actual measurement data
		expect(columnHeaders).not.toContain('Rx: Anchored Device');

		// The rotated header label carries both the centring translate and the rotation.
		// The style attribute used to declare `transform` twice, so the first was dropped.
		const headerTransform = await page
			.locator('table thead th div')
			.first()
			.evaluate((el) => getComputedStyle(el).transform);
		// translateX(-50%) rotate(180deg) => matrix(-1, 0, 0, -1, -halfWidth, 0)
		expect(headerTransform).toMatch(/^matrix\(-1, 0, 0, -1, -?\d/);

		// Verify we have the expected number of receiver columns (only those with data)
		const receiverColumns = columnHeaders.filter((header) => header?.startsWith('Rx:'));
		expect(receiverColumns).toHaveLength(1); // Only "Receiver Node"

		// Verify transmitter rows are still present
		const transmitterRows = await page.$$eval('table tbody tr', (rows) => rows.map((row) => row.querySelector('td:first-child')?.textContent?.trim()));

		expect(transmitterRows).toContain('Tx: Regular Node');
		expect(transmitterRows).toContain('Tx: Test Anchor');
		expect(transmitterRows).toContain('Tx: TX Node');
	});

	test('includes receiver columns when anchored devices have actual measurement data', async ({ page }) => {
		// Mock calibration data where an anchored device actually has receiver data
		const calibrationData = {
			matrix: {
				'Regular Node': {
					'Anchored Device': {
						distance: 3.0,
						rssi: -60,
						mapDistance: 2.8,
						diff: 0.2,
						percent: 0.071,
						rx_offset_rssi: -5
					},
					'Regular Receiver': {
						distance: 5.0,
						rssi: -70,
						mapDistance: 4.5,
						diff: 0.5,
						percent: 0.111
					}
				}
			},
			rmse: 0.456,
			r: 0.88
		};

		await mockApi(page, { stubWebSocket: true });

		// Override the calibration endpoint with our test data
		await page.route('**/api/state/calibration', (route) => {
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify(calibrationData)
			});
		});

		await page.goto('/calibration');

		// Wait for the calibration matrix to load
		await expect(page.locator('table tbody tr').first()).toBeVisible();

		// Get all column headers
		const columnHeaders = await page.$$eval(
			'table thead th',
			(headers) => headers.slice(1).map((header) => header.textContent?.trim()) // Skip first "Name" column
		);

		// Should include both receivers since they both have actual data
		expect(columnHeaders).toContain('Rx: Anchored Device');
		expect(columnHeaders).toContain('Rx: Regular Receiver');

		// Verify we have the expected number of receiver columns
		const receiverColumns = columnHeaders.filter((header) => header?.startsWith('Rx:'));
		expect(receiverColumns).toHaveLength(2);

		// Verify the data is displayed correctly in the matrix
		const firstRowCells = await page.$$eval(
			'table tbody tr:first-child td',
			(cells) => cells.slice(1).map((cell) => cell.textContent?.trim()) // Skip first "Name" cell
		);

		// Should have data for both receivers
		expect(firstRowCells).toHaveLength(2);
		expect(firstRowCells[0]).not.toBe(''); // Anchored Device column should have data
		expect(firstRowCells[1]).not.toBe(''); // Regular Receiver column should have data
	});

	test('handles matrix with no receiver data gracefully', async ({ page }) => {
		// Mock calibration data with only transmitters, no receivers
		const calibrationData = {
			matrix: {
				'Standalone Transmitter': {},
				'Another Transmitter': {}
			},
			rmse: null,
			r: null
		};

		await mockApi(page, { stubWebSocket: true });

		// Override the calibration endpoint with our test data
		await page.route('**/api/state/calibration', (route) => {
			route.fulfill({
				status: 200,
				contentType: 'application/json',
				body: JSON.stringify(calibrationData)
			});
		});

		await page.goto('/calibration');

		// Wait for the calibration matrix to load
		await expect(page.locator('table tbody tr').first()).toBeVisible();

		// Get all column headers
		const columnHeaders = await page.$$eval(
			'table thead th',
			(headers) => headers.slice(1).map((header) => header.textContent?.trim()) // Skip first "Name" column
		);

		// Should have no receiver columns
		const receiverColumns = columnHeaders.filter((header) => header?.startsWith('Rx:'));
		expect(receiverColumns).toHaveLength(0);

		// But should still show transmitter rows
		const transmitterRows = await page.$$eval('table tbody tr', (rows) => rows.map((row) => row.querySelector('td:first-child')?.textContent?.trim()));

		expect(transmitterRows).toContain('Tx: Standalone Transmitter');
		expect(transmitterRows).toContain('Tx: Another Transmitter');
	});
});
