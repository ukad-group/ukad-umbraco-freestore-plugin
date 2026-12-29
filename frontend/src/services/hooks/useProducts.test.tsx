/**
 * useUpdateProductStock (F48)
 *
 * The quick stock editor in the products list used to send `PUT /products/{id}` with only
 * `{ stockQuantity }`. The API replaces the whole product with a PUT body, so name, price and every
 * other field were wiped. A stock change must go to the stock endpoint, which touches nothing else.
 */

import type { ReactNode } from 'react';
import { afterEach, describe, expect, it, vi } from 'vitest';
import { renderHook, waitFor } from '@testing-library/react';
import { QueryClient, QueryClientProvider } from '@tanstack/react-query';
import { useUpdateProductStock } from './useProducts';

describe('useUpdateProductStock', () => {
  afterEach(() => vi.unstubAllGlobals());

  it('changes only the stock: PATCH /products/{id}/stock, never a PUT of the product', async () => {
    const fetchMock = vi.fn().mockResolvedValue(new Response(null, { status: 204 }));
    vi.stubGlobal('fetch', fetchMock);

    const queryClient = new QueryClient({ defaultOptions: { mutations: { retry: false } } });
    const wrapper = ({ children }: { children: ReactNode }) => (
      <QueryClientProvider client={queryClient}>{children}</QueryClientProvider>
    );
    const { result } = renderHook(() => useUpdateProductStock(), { wrapper });

    result.current.mutate({ productId: 'prod-12', stockQuantity: 77 });
    await waitFor(() => expect(result.current.isSuccess).toBe(true));

    const stockCall = fetchMock.mock.calls.find(([url]) => /\/products\/prod-12\/stock$/.test(String(url)));
    expect(stockCall, 'expected a call to /products/prod-12/stock').toBeDefined();
    const [, init] = stockCall!;
    expect(init.method).toBe('PATCH');
    expect(JSON.parse(init.body)).toEqual({ stockQuantity: 77 });

    // Nothing may be sent that could replace the product.
    const methods = fetchMock.mock.calls.map(([, i]) => i.method);
    expect(methods).not.toContain('PUT');
  });
});
