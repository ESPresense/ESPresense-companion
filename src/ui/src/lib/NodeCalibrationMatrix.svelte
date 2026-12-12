<script lang="ts">
	import { calibration } from '#lib/stores.js';
	import { apiFetch, apiUrl } from '#lib/api.js';
	import { getToastStore } from '#lib/toast/toastStore.js';
	import { showConfirm } from '#lib/modal/modalStore.js';
	import { tooltip } from '#lib/tooltip.js';
	import { errorColor } from '#lib/explain.js';
	import SlideToggle from '#lib/SlideToggle.svelte';
	import OptimizerAnchorFit from '#lib/OptimizerAnchorFit.svelte';
	import { onMount } from 'svelte';

	enum DataPoint {
		ErrorPercent = 0,
		ErrorMeters = 1,
		Absorption = 2,
		RxOffset = 3,
		TxRssiRef = 4,
		VarianceMeters = 5
	}

	function coloring(percent: number | null): string {
		if (percent == null) {
			return '';
		}
		return `background-color: ${errorColor(percent)}`;
	}

	function value(n1: any, data_point: number) {
		if (data_point === DataPoint.ErrorPercent) {
			return n1 ? Number(Math.round(n1.percent * 100)) + '%' : null;
		} else if (data_point >= 1 && data_point <= 5) {
			let num;
			switch (data_point) {
				case DataPoint.ErrorMeters:
					num = n1?.diff;
					break;
				case DataPoint.Absorption:
					num = n1?.absorption;
					break;
				case DataPoint.RxOffset:
					num = n1?.rx_offset_rssi;
					break;
				case DataPoint.TxRssiRef:
					num = n1?.tx_ref_rssi;
					break;
				case DataPoint.VarianceMeters:
					num = n1?.var;
					break;
			}
			return num !== null && num !== undefined ? num.toFixed(1) : 'n/a';
		}
	}

	let rxColumns: Array<string> = $derived.by(() => {
		const matrix = $calibration?.matrix ?? {};
		// eslint-disable-next-line svelte/prefer-svelte-reactivity -- temp inside $derived.by, not state
		const rxSet = new Set<string>();

		// Only include receivers that have actual data from at least one transmitter
		Object.values(matrix).forEach((n1) => {
			Object.keys(n1).forEach((key) => {
				// Only add receivers that have measurement data (not empty/null)
				if (n1[key] && Object.keys(n1[key]).length > 0) {
					rxSet.add(key);
				}
			});
		});
		return Array.from(rxSet).sort();
	});

	// Helper function to check if a transmitter is an anchored device
	function isAnchored(txName: string): boolean {
		return $calibration?.anchored?.includes(txName) ?? false;
	}

	function isExcluded(name: string): boolean {
		return $calibration?.excluded?.includes(name) ?? false;
	}

	function formatOptimizerTime(value?: string): string {
		if (!value) return 'n/a';
		return new Date(value).toLocaleString();
	}

	let data_point: DataPoint = $state(0);

	const toastStore = getToastStore();
	let autoOptimization = $state(false);
	let autoOptimizationLoaded = $state(false);
	let autoOptimizationBusy = $state(false);

	async function fetchAutoOptimizationState() {
		try {
			const data = await apiFetch<{ autoOptimize: boolean }>('/api/state/calibration/auto-optimize');
			autoOptimization = !!data.autoOptimize;
		} catch (error) {
			console.error('Error fetching auto-optimization state:', error);
			toastStore.trigger({
				message: error instanceof Error ? error.message : 'Failed to load auto-optimization state',
				background: 'preset-filled-error-500'
			});
		} finally {
			autoOptimizationLoaded = true;
		}
	}

	async function toggleAutoOptimization(desiredState: boolean) {
		if (!autoOptimizationLoaded || autoOptimizationBusy) return;
		autoOptimizationBusy = true;

		try {
			const data = await apiFetch<{ autoOptimize: boolean }>('/api/state/calibration/auto-optimize', {
				method: 'POST',
				headers: {
					'Content-Type': 'application/json'
				},
				body: JSON.stringify(desiredState)
			});

			autoOptimization = !!data.autoOptimize;
		} catch (error) {
			console.error('Error toggling auto-optimization:', error);
			autoOptimization = !desiredState;
			toastStore.trigger({
				message: error instanceof Error ? error.message : 'Failed to toggle auto-optimization',
				background: 'preset-filled-error-500'
			});
		} finally {
			autoOptimizationBusy = false;
		}
	}

	async function resetCalibration() {
		const confirmed = await showConfirm({
			title: 'Reset Calibration',
			body: 'Are you sure you want to reset the calibration? This will reset the receiver offset, tx_ref_rssi, and absorption for all nodes. This action cannot be undone.'
		});

		if (!confirmed) return;

		try {
			const response = await fetch(apiUrl('/api/state/calibration/reset'), { method: 'POST' });
			if (response.ok) {
				await calibration.refresh();
				toastStore.trigger({
					message: 'Calibration reset successfully',
					background: 'preset-filled-success-500'
				});
			} else {
				const errorText = await response.text();
				throw new Error(`Server error ${response.status}: ${errorText}`);
			}
		} catch (error: any) {
			console.error('Error resetting calibration:', error);
			toastStore.trigger({
				message: `Failed to reset calibration: ${error.message}`,
				background: 'preset-filled-error-500'
			});
		}
	}

	onMount(fetchAutoOptimizationState);
</script>

<!-- Retrigger CI on $(date) -->

<div data-testid="calibration-content">
	<div class="w-full px-4 py-2">
		{#if $calibration?.optimizerState}
			<div class="card preset-tonal mb-4 p-4">
				<div class="flex flex-wrap items-start justify-between gap-3">
					<div>
						<div class="flex items-center gap-2">
							<h2 class="font-semibold">Auto Optimization</h2>
							<span class="badge preset-filled-surface-500">{$calibration.optimizerState.phase}</span>
						</div>
						<p class="text-surface-600-400 mt-1 text-sm">{$calibration.optimizerState.message}</p>
					</div>
					{#if $calibration.optimizerState.optimizers}
						<div class="text-right text-sm">
							<div class="text-surface-600-400">Optimizer</div>
							<div class="font-medium">{$calibration.optimizerState.optimizers}</div>
						</div>
					{/if}
				</div>

				<div class="mt-4 grid grid-cols-2 gap-3 text-sm md:grid-cols-4">
					<div>
						<div class="text-surface-600-400">Collected</div>
						<div class="font-medium">{$calibration.optimizerState.snapshotCount} snapshots / {$calibration.optimizerState.measurementCount} measurements</div>
					</div>
					<div>
						<div class="text-surface-600-400">Train / Validate</div>
						<div class="font-medium">{$calibration.optimizerState.trainingSamples} / {$calibration.optimizerState.validationSamples} samples</div>
					</div>
					<div>
						<div class="text-surface-600-400">Last Run</div>
						<div class="font-medium">{formatOptimizerTime($calibration.optimizerState.lastRunAt)}</div>
					</div>
					<div>
						<div class="text-surface-600-400">Next Run</div>
						<div class="font-medium">{formatOptimizerTime($calibration.optimizerState.nextRunAt)}</div>
					</div>
				</div>

				{#if $calibration.optimizerState.leaseHolder}
					<div class="border-surface-300-700 mt-3 border-t pt-3 text-sm">
						<span class="text-surface-600-400">Lease:</span>
						<span class="ml-1 font-medium">{$calibration.optimizerState.leaseHolder}</span>
						{#if $calibration.optimizerState.leaseExpiresAt}
							<span class="text-surface-600-400 ml-1">until {formatOptimizerTime($calibration.optimizerState.leaseExpiresAt)}</span>
						{/if}
					</div>
				{/if}
				{#if $calibration.optimizerState.lastOutcome}
					<div class="border-surface-300-700 mt-3 border-t pt-3 text-sm">
						<span class="text-surface-600-400">Last outcome:</span>
						<span class="ml-1">{$calibration.optimizerState.lastOutcome}</span>
					</div>
				{/if}
				<OptimizerAnchorFit lastRunAt={$calibration.optimizerState.lastRunAt} />
			</div>
		{/if}

		{#if $calibration?.nodes && Object.keys($calibration.nodes).length}
			<details class="card preset-tonal p-4 mb-4">
				<summary class="cursor-pointer font-semibold">Node calibration settings</summary>
				<div class="overflow-x-auto mt-3">
					<table class="table text-sm">
						<thead><tr><th>Node</th><th>Antenna</th><th>Azimuth</th><th>Elevation</th><th>Absorption</th><th>Receiver offset</th><th>TX reference</th></tr></thead>
						<tbody>
							{#each Object.entries($calibration.nodes) as [id, node] (id)}
								<tr><td>{node.name ?? id}</td><td>{node.antenna ?? 'Isotropic'}</td><td>{node.azimuth != null ? `${node.azimuth}°` : 'Uncalibrated'}</td><td>{node.elevation != null ? `${node.elevation}°` : 'Uncalibrated'}</td><td>{node.absorption ?? 'Default'}</td><td>{node.rxOffsetRssi ?? 'Default'}</td><td>{node.txRefRssi ?? 'Default'}</td></tr>
							{/each}
						</tbody>
					</table>
				</div>
			</details>
		{/if}
		<!-- Calibration Statistics -->
		{#if $calibration?.optimizerState}
			<div class="grid grid-cols-1 md:grid-cols-2 lg:grid-cols-4 gap-4 mb-6">
				<div class="card p-4 preset-tonal">
					<div class="text-2xl font-bold text-primary-500">{$calibration?.rmse?.toFixed(3) ?? 'n/a'}</div>
					<div class="text-sm text-surface-600-400">Current RMSE (m)</div>
				</div>
				<div class="card p-4 preset-tonal">
					<div class="text-2xl font-bold text-primary-500">{$calibration?.r?.toFixed(3) ?? 'n/a'}</div>
					<div class="text-sm text-surface-600-400">Current R</div>
				</div>
				<div class="card p-4 preset-tonal">
					<div class="text-2xl font-bold text-success-500">{$calibration?.bestRMSE?.toFixed(3) ?? 'n/a'}</div>
					<div class="text-sm text-surface-600-400">Best Seen RMSE (m)</div>
				</div>
				<div class="card p-4 preset-tonal">
					<div class="text-2xl font-bold text-success-500">{$calibration?.bestR?.toFixed(3) ?? 'n/a'}</div>
					<div class="text-sm text-surface-600-400">Best Seen R</div>
				</div>
			</div>
		{/if}

		{#if $calibration?.matrix}
			<div class="card">
				<header class="text-lg font-semibold mb-4">Node Calibration</header>
				{#if $calibration.excluded?.length}
					<p class="text-sm text-surface-600-400 mb-4">⊘ Excluded from automatic calibration. Readings stay visible; summary metrics use included links.</p>
				{/if}
				<div class="space-y-4">
					<div class="flex flex-col gap-6 rounded-lg border border-surface-300-700 bg-surface-50-950 p-4 shadow-sm">
						<div class="flex flex-wrap items-center justify-between gap-3">
							<div class="flex flex-wrap items-center gap-2">
								<button class="btn {data_point === 0 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 0)}>Error %</button>
								<button class="btn {data_point === 1 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 1)}>Error (m)</button>
								<button class="btn {data_point === 2 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 2)}>Absorption</button>
								<button class="btn {data_point === 3 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 3)}>Receiver offset</button>
								<button class="btn {data_point === 4 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 4)}>Tx Rssi Ref</button>
								<button class="btn {data_point === 5 ? 'preset-filled-primary-500' : 'preset-ghost-surface-500'}" onclick={() => (data_point = 5)}>Variance (m)</button>
							</div>
							<div class="flex flex-wrap items-center gap-3">
								<SlideToggle name="auto-optimization" bind:checked={autoOptimization} disabled={!autoOptimizationLoaded || autoOptimizationBusy} onchange={toggleAutoOptimization}>Auto Optimization</SlideToggle>
								<button class="btn preset-filled-warning-500" onclick={resetCalibration}> Reset Calibration </button>
							</div>
						</div>
					</div>
					<div class="overflow-x-auto">
						<table class="table">
							<thead>
								<tr>
									<th style="text-align: center; color: oklch(1 0 none);">Name</th>
									{#each rxColumns as id}
										<th class="h-32 whitespace-nowrap px-2 py-1 min-w-10" style="position: relative;">
											<div style="writing-mode: vertical-rl; text-orientation: mixed; position: absolute; bottom: 8px; left: 50%; transform-origin: center; transform: translateX(-50%) rotate(180deg); white-space: nowrap; color: oklch(1 0 none);">
												Rx: {id}{#if isExcluded(id)}
													<span class="opacity-70" aria-label="Excluded from automatic calibration" use:tooltip={'Excluded from automatic calibration'}>⊘</span>
												{/if}
											</div>
										</th>
									{/each}
								</tr>
							</thead>
							<tbody>
								{#each Object.entries($calibration.matrix).sort((a, b) => a[0].localeCompare(b[0])) as [id1, n1] (id1)}
									<tr>
										<td style="text-align: right; white-space: nowrap;">
											Tx: {id1}{#if isAnchored(id1)}
												📍{/if}
											{#if isExcluded(id1)}
												<span class="opacity-70" aria-label="Excluded from automatic calibration" use:tooltip={'Excluded from automatic calibration'}>⊘</span>
											{/if}
										</td>
										{#each rxColumns as id2 (id2)}
											<td style="text-align: center; {coloring(n1[id2]?.percent)}" use:tooltip={n1[id2] ? `Map Distance ${n1[id2].mapDistance?.toFixed(1)} - Measured ${n1[id2]?.distance?.toFixed(1)} = Error ${n1[id2]?.diff?.toFixed(1)}` : 'No beacon Received in last 30 seconds'}>
												{#if n1[id2]}{value(n1[id2], data_point)}{/if}
											</td>
										{/each}
									</tr>
								{/each}
							</tbody>
						</table>
					</div>
				</div>
			</div>
		{:else}
			<div class="text-center py-8 text-surface-600-400">Loading calibration data...</div>
		{/if}
	</div>
</div>
