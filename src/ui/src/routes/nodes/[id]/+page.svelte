<script lang="ts">
	import { apiFetch } from '#lib/api.js';
	import { nodes } from '#lib/stores.js';
	import { readable } from 'svelte/store';
	import type { NodeSettingDetails } from '#lib/types.js';
	import { Accordion } from '@skeletonlabs/skeleton-svelte';

	import Map from '#lib/Map.svelte';
	import NodeBreadcrumb from '#lib/NodeBreadcrumb.svelte';
	import CalibrationParticipation from '#lib/CalibrationParticipation.svelte';

	// Only `data` is a real route prop; floorId is local state bound to child components.
	let { data = {} as NodeSettingDetails }: { data?: NodeSettingDetails } = $props();
	let floorId = $state<string | null>(null);
	const node = $derived($nodes.find((d) => d.id === data.settings?.id));

	// Initialize floorId to the first floor the node is actually on
	$effect(() => {
		const firstFloor = node?.floors?.[0] ?? null;

		if (!floorId && firstFloor) {
			floorId = firstFloor;
		}
	});

	let accordionValue = $state(['details']);

	const nodeDetails = readable<NodeSettingDetails['details']>([], (set) => {
		async function fetchAndSet() {
			// `node` is looked up in the nodes store, which is empty on first paint, so this
			// polled GET used to go to /api/node/undefined. The route's own data always has
			// the id — it's what `node` is found by — so use that and skip the tick without it.
			const id = data.settings?.id;
			if (!id) return;
			try {
				const result = await apiFetch<NodeSettingDetails>(`/api/node/${encodeURIComponent(id)}`);
				set(result.details);
			} catch (ex) {
				console.error(ex);
			}
		}

		fetchAndSet();
		const interval = setInterval(() => {
			fetchAndSet();
		}, 1000);

		return function stop() {
			clearInterval(interval);
		};
	});
</script>

<svelte:head>
	<title>ESPresense Companion: Node Detail</title>
</svelte:head>

<div class="flex h-full min-h-0">
	<div class="flex flex-col flex-grow min-h-0">
		<!-- Breadcrumb Navigation -->
		<NodeBreadcrumb nodeName={node?.name || node?.id || 'Unknown Node'} bind:currentFloorId={floorId} {node} />

		<div class="grid flex-1 min-h-0">
			<Map deviceId="none" nodeId={data.settings?.id} bind:floorId exclusive={true} />
		</div>
	</div>
	<div class="w-64 z-1 max-h-screen overflow-auto">
		{#if data.settings?.id}
			<div class="p-4 border-b border-surface-300-700">
				<CalibrationParticipation id={data.settings.id} kind="node" />
			</div>
		{/if}
		<Accordion value={accordionValue} collapsible onValueChange={({ value }) => (accordionValue = value)}>
			<Accordion.Item value="details">
				<Accordion.ItemTrigger>
					<h3 class="h3">Details</h3>
				</Accordion.ItemTrigger>
				<Accordion.ItemContent>
					<div class="space-y-4">
						{#if $nodeDetails}
							{#each $nodeDetails as d}
								<label class="flex flex-col gap-1">
									<span>{d.key}</span>
									<input class="input" type="text" disabled bind:value={d.value} />
								</label>
							{/each}
						{/if}
					</div>
				</Accordion.ItemContent>
			</Accordion.Item>
		</Accordion>
	</div>
</div>
