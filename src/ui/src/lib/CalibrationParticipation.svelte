<script lang="ts">
	import { apiFetch } from '#lib/api.js';
	import { config } from '#lib/stores.js';

	interface Props {
		id: string;
		kind?: 'node' | 'device';
	}

	type Participation = { id: string; enabled: boolean };

	let { id, kind = 'device' }: Props = $props();
	let enabled = $state(true);
	let loading = $state(true);
	let saving = $state(false);
	let error = $state('');
	let loadedId = $state<string | null>(null);
	let retry = $state(0);
	let generation = 0;
	let excludedByConfig = $derived(($config?.optimization?.exclude ?? []).some((excluded) => typeof excluded === 'string' && excluded.toLowerCase() === id.toLowerCase()));

	const url = (targetId: string) => `/api/state/calibration/participation?id=${encodeURIComponent(targetId)}`;

	$effect(() => {
		const targetId = id;
		void retry;
		void excludedByConfig;
		generation++;
		const controller = new AbortController();
		loading = true;
		saving = false;
		loadedId = null;
		error = '';
		apiFetch<Participation>(url(targetId), { signal: controller.signal })
			.then((participation) => {
				if (controller.signal.aborted) return;
				enabled = participation.enabled;
				loadedId = targetId;
			})
			.catch((cause) => {
				if (!controller.signal.aborted) error = cause instanceof Error ? cause.message : 'Could not load calibration setting.';
			})
			.finally(() => {
				if (!controller.signal.aborted) loading = false;
			});
		return () => controller.abort();
	});

	async function save(nextEnabled: boolean) {
		const targetId = id;
		const currentGeneration = generation;
		const previous = enabled;
		enabled = nextEnabled;
		saving = true;
		error = '';
		try {
			const participation = await apiFetch<Participation>(url(targetId), {
				method: 'PUT',
				headers: { 'Content-Type': 'application/json' },
				body: JSON.stringify(nextEnabled)
			});
			if (id === targetId && generation === currentGeneration) enabled = participation.enabled;
		} catch (cause) {
			if (id === targetId && generation === currentGeneration) {
				enabled = previous;
				error = cause instanceof Error ? cause.message : 'Could not save calibration setting.';
			}
		} finally {
			if (id === targetId && generation === currentGeneration) saving = false;
		}
	}
</script>

<section class="space-y-3" aria-label="Calibration participation">
	<h3 class="text-lg font-semibold">Calibration</h3>
	<label class="flex items-center gap-2">
		<input type="checkbox" class="checkbox" checked={enabled} disabled={loading || saving || loadedId !== id} onchange={(event) => save(event.currentTarget.checked)} />
		<span>Use for calibration</span>
	</label>
	<p class="text-sm text-surface-600-400">
		{#if kind === 'node'}
			Use this node's transmit and receive links to fit automatic calibration. Turning this off keeps its position and live readings.
		{:else}
			Use this device's known position to calibrate receivers. Turning this off keeps it anchored and visible.
		{/if}
	</p>
	<p class="text-sm text-surface-600-400" role="status">
		{#if loading}Loading calibration setting…{:else if saving}Saving…{:else if loadedId === id}{enabled ? 'Included in automatic calibration' : 'Excluded from automatic calibration'}{/if}
	</p>
	{#if error}
		<p class="text-sm text-error-600-400" role="alert">{error}</p>
		{#if loadedId !== id}
			<button class="btn btn-sm preset-tonal" onclick={() => retry++}>Retry</button>
		{/if}
	{/if}
</section>
