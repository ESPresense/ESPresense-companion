<script lang="ts">
	import type { NodeSetting } from './types';

	interface Props {
		settings: NodeSetting; // Assume parent handles loading and provides this
	}

	let { settings = $bindable() }: Props = $props();

	// The API keeps rxAdjRssi in the older subtracted convention (rssi = raw - rxAdjRssi). The field shows
	// firmware v5's Receiver offset (rx_offset_rssi), which is added to every reading: its negation.
	const negate = (v: number | null | undefined): number | null => (v == null || Number.isNaN(v) ? null : v === 0 ? 0 : -v);
	const getReceiverOffset = () => negate(settings.calibration.rxAdjRssi);
	const setReceiverOffset = (v: number | null) => (settings.calibration.rxAdjRssi = negate(v));
</script>

{#if settings}
	<div class="space-y-4">
		<label class="label">
			<span class="text-surface-800-200">ID</span>
			<input class="input" type="text" disabled bind:value={settings.id} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Name</span>
			<input class="input" type="text" bind:value={settings.name} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Absorption</span>
			<input class="input" type="number" bind:value={settings.calibration.absorption} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Receiver offset (dB)</span>
			<input class="input" type="number" bind:value={getReceiverOffset, setReceiverOffset} />
			<span class="text-xs text-surface-600-400">Added to every RSSI reading this node receives. 0 is the default.</span>
		</label>
		<label class="label">
			<span class="text-surface-800-200">Tx Ref Rssi</span>
			<input class="input" type="number" bind:value={settings.calibration.txRefRssi} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Max Distance</span>
			<input class="input" type="number" bind:value={settings.filtering.maxDistance} />
		</label>
	</div>
{:else}
	<div class="text-center text-surface-600-400">Node settings not available.</div>
{/if}
