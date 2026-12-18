import { clsx, type ClassValue } from "clsx";
import { twMerge } from "tailwind-merge";

const MAX_CACHE_ENTRIES = 500;
const mergeCache = new Map<string, string>();

export function cn(...inputs: ClassValue[]) {
  const raw = clsx(inputs);
  if (!raw) return "";
  const cached = mergeCache.get(raw);
  if (cached !== undefined) return cached;
  const merged = twMerge(raw);
  if (mergeCache.size >= MAX_CACHE_ENTRIES) {
    mergeCache.clear();
  }
  mergeCache.set(raw, merged);
  return merged;
}
