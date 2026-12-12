<script lang="ts">
	import { untrack } from 'svelte';
	import { apiFetch } from '#lib/api.js';
	import type { NodeConfig, NodeSetting } from '#lib/types.js';
	import { getToastStore } from '#lib/toast/toastStore.js';
	import NodeConfigFields from '../NodeConfigFields.svelte';
	import NodeSettings from '../NodeSettings.svelte';

	interface Props {
		parent?: any; // The Svelte parent component that triggered the modal (for backward compatibility)
		nodeConfig: NodeConfig; // The node's config.yaml entry, or the defaults for one that has none
		configId?: string | null; // The id that entry is saved under now; null when adding a node
		nodeSetting?: NodeSetting | null; // The settings the node itself holds; absent while it is offline
		onclose?: () => void; // supplied by ComponentModal
	}

	let { parent = undefined, nodeConfig, configId = null, nodeSetting = null, onclose }: Props = $props();

	const toastStore = getToastStore();

	// Local copies taken once, so Cancel leaves what was passed in untouched.
	const original = untrack(() => ({ config: nodeConfig, settings: nodeSetting, isNew: configId == null }));
	let localConfig: NodeConfig = $state(JSON.parse(JSON.stringify(original.config)));
	// A position written short in config.yaml (point: [1, 2]) loads with the rest as 0; show it the same way.
	const point = original.config.point?.length ? [0, 1, 2].map((i) => original.config.point![i] ?? 0) : null;
	let position = $state({ x: point?.[0] ?? null, y: point?.[1] ?? null, z: point?.[2] ?? null });
	let localSettings: NodeSetting | null = $state(original.settings ? JSON.parse(JSON.stringify(original.settings)) : null);
	let isSaving = $state(false);

	const isNew = original.isNew;
	const number = (value: unknown) => (value === '' || value === null || value === undefined || isNaN(Number(value)) ? null : Number(value));

	function entry(): NodeConfig {
		const [x, y, z] = [number(position.x), number(position.y), number(position.z)];
		const placed = x !== null || y !== null || z !== null;
		if (placed && (x === null || y === null || z === null)) throw new Error('A position needs X, Y and Z. Clear all three for a node without one.');
		return {
			id: localConfig.id?.trim() || null,
			name: localConfig.name?.trim() || null,
			point: placed ? [x!, y!, z!] : null,
			// null is the default, every floor; an empty list is a node on none of them
			floors: localConfig.floors ?? null,
			stationary: localConfig.stationary,
			calibrate: localConfig.calibrate,
			...(localConfig.antenna ? { antenna: localConfig.antenna } : {})
		};
	}

	async function save() {
		isSaving = true;
		try {
			const next = entry();
			// config.yaml is only rewritten when the entry changed.
			if (isNew || JSON.stringify(next) !== JSON.stringify(nodeConfig)) {
				await apiFetch(isNew ? '/api/node/config' : `/api/node/${encodeURIComponent(configId!)}/config`, {
					method: isNew ? 'POST' : 'PUT',
					headers: { 'Content-Type': 'application/json' },
					body: JSON.stringify(next)
				});
			}

			if (localSettings && JSON.stringify(localSettings) !== JSON.stringify(nodeSetting)) {
				await apiFetch(`/api/node/${encodeURIComponent(nodeSetting?.id ?? '')}`, {
					method: 'PUT',
					headers: { 'Content-Type': 'application/json' },
					body: JSON.stringify(localSettings)
				});
			}

			toastStore.trigger({ message: isNew ? 'Node added to config.yaml' : 'Node saved', background: 'preset-filled-success-500' });

			if (parent && parent.onSettingsSaved) parent.onSettingsSaved(localSettings);
			close();
		} catch (e) {
			console.error('Error saving node:', e);
			toastStore.trigger({ message: e instanceof Error ? `Error saving: ${e.message}` : 'An unknown error occurred while saving.', background: 'preset-filled-error-500' });
		} finally {
			isSaving = false;
		}
	}

	function close() {
		if (parent && parent.onClose) parent.onClose();
		else onclose?.();
	}
</script>

<!-- Modal content - styling handled by ComponentModal wrapper -->
<div class="space-y-4">
	<header class="text-xl font-bold mb-4">
		{isNew ? 'Add node' : `Edit ${nodeConfig.name || nodeConfig.id}`}
	</header>

	<section class="space-y-4" aria-label="config.yaml">
		<h3 class="text-sm font-semibold uppercase tracking-wider text-surface-600-400">Saved to config.yaml</h3>
		<NodeConfigFields bind:node={localConfig} bind:position />
	</section>

	{#if localSettings}
		<section class="space-y-4 border-t border-surface-300-700 pt-4" aria-label="Node settings">
			<h3 class="text-sm font-semibold uppercase tracking-wider text-surface-600-400">Sent to the node</h3>
			<NodeSettings bind:settings={localSettings} />
		</section>
	{/if}

	<footer class="modal-footer flex justify-end space-x-2 pt-4">
		<button class="btn" onclick={close} disabled={isSaving}>Cancel</button>
		<button class="btn preset-filled-primary-500" onclick={save} disabled={isSaving}>{isSaving ? 'Saving...' : 'Save'}</button>
	</footer>
</div>
