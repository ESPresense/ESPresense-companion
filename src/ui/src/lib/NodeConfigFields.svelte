<script lang="ts">
	import { config } from '#lib/stores.js';
	import type { NodeConfig } from '#lib/types.js';

	interface Props {
		node: NodeConfig; // The node's config.yaml entry; the parent saves it
		position: { x: number | null; y: number | null; z: number | null };
	}

	let { node = $bindable(), position = $bindable() }: Props = $props();

	// floors: null means every floor (the default); a list, even an empty one, means exactly those.
	function toggleAllFloors(on: boolean) {
		node.floors = on ? null : ($config?.floors ?? []).map((f) => f.id);
	}

	function toggleFloor(id: string, on: boolean) {
		const floors = (node.floors ?? []).filter((f) => f !== id);
		node.floors = on ? [...floors, id] : floors;
	}
</script>

<div class="space-y-4">
	<label class="label">
		<span class="text-surface-800-200">ID</span>
		<input class="input" type="text" placeholder="From the name when empty" bind:value={node.id} />
		<span class="text-xs text-surface-600-400">The id the node reports under (its MQTT room name).</span>
	</label>
	<label class="label">
		<span class="text-surface-800-200">Name</span>
		<input class="input" type="text" bind:value={node.name} />
	</label>
	<label class="label">
		<span class="text-surface-800-200">Antenna profile</span>
		<input class="input" type="text" placeholder="Isotropic when empty" bind:value={node.antenna} />
		<span class="text-xs text-surface-600-400">A built-in profile such as pcb_ifa, or a custom profile from config.yaml.</span>
	</label>
	<div class="grid gap-3 sm:grid-cols-3">
		<label class="label">
			<span class="text-surface-800-200">X (meters)</span>
			<input class="input" type="number" step="0.01" bind:value={position.x} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Y (meters)</span>
			<input class="input" type="number" step="0.01" bind:value={position.y} />
		</label>
		<label class="label">
			<span class="text-surface-800-200">Z (meters)</span>
			<input class="input" type="number" step="0.01" bind:value={position.z} />
		</label>
	</div>
	{#if $config?.floors?.length}
		<fieldset class="space-y-1">
			<legend class="text-surface-800-200">Floors</legend>
			<label class="inline-flex items-center space-x-2">
				<input type="checkbox" class="checkbox" checked={node.floors == null} onchange={(event) => toggleAllFloors(event.currentTarget.checked)} />
				<span>All floors</span>
			</label>
			<div class="flex flex-wrap gap-x-4 gap-y-1" class:hidden={node.floors == null}>
				{#each $config.floors as floor (floor.id)}
					<label class="inline-flex items-center space-x-2">
						<input type="checkbox" class="checkbox" checked={node.floors?.includes(floor.id) ?? false} onchange={(event) => toggleFloor(floor.id, event.currentTarget.checked)} />
						<span>{floor.name ?? floor.id}</span>
					</label>
				{/each}
			</div>
		</fieldset>
	{/if}
	<label class="label inline-flex items-center space-x-2">
		<input type="checkbox" class="checkbox" bind:checked={node.stationary} />
		<span class="text-surface-800-200">Stationary</span>
	</label>
	<p class="text-xs text-surface-600-400">Turn off for a node that moves, such as one in a car.</p>
	<label class="label inline-flex items-center space-x-2">
		<input type="checkbox" class="checkbox" bind:checked={node.calibrate} />
		<span class="text-surface-800-200">Use for calibration</span>
	</label>
	<p class="text-xs text-surface-600-400">Turn off for a node whose radio can't be trusted. It keeps its position and still locates devices.</p>
</div>
