<script lang="ts">
	import { apiFetch } from '#lib/api.js';
	import { devices, includedDevice } from '#lib/stores.js';
	import { readable } from 'svelte/store';
	import type { DeviceExplanation, DeviceSetting } from '#lib/types.js';
	import { Accordion } from '@skeletonlabs/skeleton-svelte';

	import Map from '#lib/Map.svelte';
	import DeviceBreadcrumb from '#lib/DeviceBreadcrumb.svelte';
	import DeviceExplain from '#lib/DeviceExplain.svelte';
	import DeviceHistoryPanel from '#lib/DeviceHistoryPanel.svelte';
	import CalibrationParticipation from '#lib/CalibrationParticipation.svelte';
	import type { HistoryView } from '#lib/history.js';

	let { data = {} }: { data: { settings?: DeviceSetting } } = $props();

	let device = $derived($devices?.find((d) => d.id === data.settings?.id));
	let anchored = $derived(device?.isAnchored || (data.settings?.x != null && data.settings?.y != null && data.settings?.z != null));

	let history = $state.raw<HistoryView | null>(null);
	// Showing the past: the map follows the stored fix's floor, and the explanation (which describes the present) comes off.
	let scrubbing = $derived(history != null && !history.live);
	let floorId = $derived(scrubbing && history?.floor ? history.floor.id : device?.floor?.id);

	$effect(() => {
		includedDevice.set(data.settings?.id ?? null);
		return () => includedDevice.set(null);
	});

	let accordionValue = $state(['explain']);

	const explanation = readable<DeviceExplanation | null>(null, (set) => {
		const deviceId = data.settings?.id;
		if (!deviceId) return () => {};
		const url = `/api/device/${encodeURIComponent(deviceId)}/explain`;

		async function fetchAndSet() {
			try {
				set(await apiFetch<DeviceExplanation>(url));
			} catch (ex) {
				console.error(`Error fetching device explanation: ${ex instanceof Error ? ex.message : String(ex)}`);
				set(null);
			}
		}

		fetchAndSet();
		const interval = setInterval(fetchAndSet, 1000);

		return () => clearInterval(interval);
	});
</script>

<svelte:head>
	<title>ESPresense Companion: Device Detail</title>
</svelte:head>

<div class="flex h-full min-h-0">
	<div class="flex flex-col flex-grow min-h-0">
		<!-- Breadcrumb Navigation -->
		<DeviceBreadcrumb deviceId={data.settings?.id} deviceName={device?.name || device?.id || 'Unknown Device'} currentView="map" />

		<div class="grid flex-1 min-h-0">
			<Map deviceId={data.settings?.id} {floorId} explanation={scrubbing ? null : $explanation} exclusive={true} {history} />
		</div>
		{#if data.settings?.id}
			<DeviceHistoryPanel deviceId={data.settings.id} onview={(view) => (history = view)} />
		{/if}
	</div>
	<div class="w-80 flex-shrink-0 bg-surface-100-800 border-l border-surface-300-700 overflow-auto">
		{#if anchored && data.settings?.id}
			<div class="p-4 border-b border-surface-300-700">
				<CalibrationParticipation id={data.settings.id} />
			</div>
		{/if}
		<Accordion value={accordionValue} onValueChange={({ value }) => (accordionValue = value)}>
			<Accordion.Item value="explain">
				<Accordion.ItemTrigger>
					<h3 class="text-lg font-semibold">Explain this fix</h3>
				</Accordion.ItemTrigger>
				<Accordion.ItemContent>
					<DeviceExplain explanation={$explanation} />
				</Accordion.ItemContent>
			</Accordion.Item>
		</Accordion>
	</div>
</div>
