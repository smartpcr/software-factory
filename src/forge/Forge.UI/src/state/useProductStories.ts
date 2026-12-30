// Shared loader for the active product's stories.
//
// Every view that lists stories used to fetch once per product, so a story
// created afterwards stayed hidden until a page reload. Views now also
// re-fetch when the tick below moves. It is bumped by the server's
// `story.changed` event (created / updated / deleted, from any tab or
// agent), by a hub reconnect (events may have been missed), and by
// NewStoryModal, so a new story shows even while the hub is offline.
import { useEffect, useState, type Dispatch, type SetStateAction } from 'react';
import { create } from 'zustand';
import type { ProductStory } from '@/types';
import { forgeApi } from '@/api/forgeApi';

interface ProductStoriesTick {
  tick: number;
  bump: () => void;
}

export const useProductStoriesTick = create<ProductStoriesTick>((set) => ({
  tick: 0,
  bump: () => set((s) => ({ tick: s.tick + 1 })),
}));

/** Stories of a product, re-fetched on every story change. The setter is for
 *  showing a local edit or delete before the re-fetch lands. */
export function useProductStories(
  productId: string | null | undefined,
): [ProductStory[], Dispatch<SetStateAction<ProductStory[]>>] {
  const tick = useProductStoriesTick((s) => s.tick);
  const [stories, setStories] = useState<ProductStory[]>([]);
  useEffect(() => {
    if (!productId) return;
    let cancelled = false;
    forgeApi.listProductStories(productId)
      .then((s) => { if (!cancelled) setStories(s); })
      .catch(() => { /* best effort: keep the last list */ });
    return () => { cancelled = true; };
  }, [productId, tick]);
  return [stories, setStories];
}
