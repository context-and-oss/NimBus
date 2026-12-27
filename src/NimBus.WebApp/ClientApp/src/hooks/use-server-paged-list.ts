import { useCallback, useEffect, useMemo, useRef, useState } from "react";
import type { ServerPagingProps } from "components/data-table/data-table-new";

export interface ServerPageResult<T> {
  items: T[];
  continuationToken?: string;
}

export interface UseServerPagedListOptions<T> {
  pageSize: number;
  fetchPage: (
    continuationToken: string | undefined,
    pageSize: number,
  ) => Promise<ServerPageResult<T>>;
  refreshNonce?: number;
  errorMessage: string;
}

export interface UseServerPagedListResult<T> {
  items: T[];
  loading: boolean;
  error: string | null;
  serverPaging: ServerPagingProps;
}

/**
 * Manages server-paged lists backed by a continuation token, caching visited
 * pages in memory so Previous/Next step through server pages without re-fetching
 * already-loaded pages or duplicating rows when client-side sorting is active.
 */
export function useServerPagedList<T>({
  pageSize,
  fetchPage,
  refreshNonce = 0,
  errorMessage,
}: UseServerPagedListOptions<T>): UseServerPagedListResult<T> {
  const [{ pages, pageIndex }, setPageState] = useState<{
    pages: T[][];
    pageIndex: number;
  }>({ pages: [], pageIndex: 0 });
  const [continuationToken, setContinuationToken] = useState<
    string | undefined
  >(undefined);
  const [loading, setLoading] = useState(true);
  const [error, setError] = useState<string | null>(null);

  // Bumped on every fetch (initial load, filter/page-size reset, or Next).
  // A late response from an older request is ignored when its ticket no longer
  // matches the latest in-flight request or after the hook unmounts.
  const fetchTicket = useRef(0);
  const mountedRef = useRef(true);

  useEffect(() => {
    mountedRef.current = true;
    return () => {
      mountedRef.current = false;
    };
  }, []);

  useEffect(() => {
    let active = true;
    const ticket = ++fetchTicket.current;
    setPageState({ pages: [], pageIndex: 0 });
    setContinuationToken(undefined);
    setError(null);
    setLoading(true);

    fetchPage(undefined, pageSize)
      .then((result) => {
        if (!active || !mountedRef.current || ticket !== fetchTicket.current) {
          return;
        }
        setPageState({ pages: [result.items], pageIndex: 0 });
        setContinuationToken(result.continuationToken || undefined);
      })
      .catch((err) => {
        if (!active || !mountedRef.current || ticket !== fetchTicket.current) {
          return;
        }
        console.error(errorMessage, err);
        setError(errorMessage);
      })
      .finally(() => {
        if (active && mountedRef.current && ticket === fetchTicket.current) {
          setLoading(false);
        }
      });

    return () => {
      active = false;
    };
  }, [fetchPage, pageSize, refreshNonce, errorMessage]);

  const goPrevious = useCallback(() => {
    if (loading) return;
    setError(null);
    setPageState((prev) => ({
      pages: prev.pages,
      pageIndex: prev.pageIndex > 0 ? prev.pageIndex - 1 : 0,
    }));
  }, [loading]);

  const goNext = useCallback(() => {
    if (loading) return;

    if (pageIndex + 1 < pages.length) {
      setError(null);
      setPageState((prev) => ({
        pages: prev.pages,
        pageIndex: prev.pageIndex + 1,
      }));
      return;
    }

    if (!continuationToken) return;

    const ticket = ++fetchTicket.current;
    const token = continuationToken;
    setLoading(true);
    setError(null);

    fetchPage(token, pageSize)
      .then((result) => {
        if (!mountedRef.current || ticket !== fetchTicket.current) return;
        const nextToken = result.continuationToken || undefined;
        if (result.items.length === 0 && !nextToken) {
          // When the continuation token runs out on an empty page (exact
          // multiples on SQL Server, or trailing empty pages on Cosmos DB),
          // drop all trailing empty pages and return to the last populated page
          // so the final total matches the loaded pages with no blank tail.
          setPageState((prev) => {
            let lastPopulated = prev.pages.length - 1;
            while (lastPopulated > 0 && prev.pages[lastPopulated].length === 0) {
              lastPopulated--;
            }
            const trimmed = prev.pages.slice(0, lastPopulated + 1);
            return {
              pages: trimmed,
              pageIndex: Math.max(0, trimmed.length - 1),
            };
          });
          setContinuationToken(undefined);
          return;
        }
        setPageState((prev) => ({
          pages: [...prev.pages, result.items],
          pageIndex: prev.pageIndex + 1,
        }));
        setContinuationToken(nextToken);
      })
      .catch((err) => {
        if (!mountedRef.current || ticket !== fetchTicket.current) return;
        console.error(errorMessage, err);
        setError(errorMessage);
      })
      .finally(() => {
        if (mountedRef.current && ticket === fetchTicket.current) {
          setLoading(false);
        }
      });
  }, [loading, pageIndex, pages.length, continuationToken, fetchPage, pageSize, errorMessage]);

  const items = pages[pageIndex] ?? [];

  const serverPaging = useMemo<ServerPagingProps>(() => {
    let rowsBefore = 0;
    for (let i = 0; i < pageIndex; i++) {
      rowsBefore += pages[i]?.length ?? 0;
    }
    let totalLoaded = rowsBefore;
    for (let i = pageIndex; i < pages.length; i++) {
      totalLoaded += pages[i]?.length ?? 0;
    }
    const currentCount = pages[pageIndex]?.length ?? 0;
    const hasMore = Boolean(continuationToken);

    return {
      pageIndex,
      pageCount: Math.max(pages.length, 1),
      hasLoaded: pages.length > 0,
      hasMore,
      canPrevious: pageIndex > 0,
      canNext: pageIndex + 1 < pages.length || hasMore,
      rangeStart: currentCount > 0 ? rowsBefore + 1 : 0,
      rangeEnd: rowsBefore + currentCount,
      totalLoaded,
      onPrevious: goPrevious,
      onNext: goNext,
    };
  }, [pages, pageIndex, continuationToken, goPrevious, goNext]);

  return { items, loading, error, serverPaging };
}
