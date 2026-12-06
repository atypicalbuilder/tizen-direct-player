// The TV MCP server shares one API client promise across tool calls and retries after a failed load.
import assert from 'node:assert/strict';
import test from 'node:test';
import { cachedClient } from '../server.mjs';

class CountingPromise extends Promise {
  static catches = 0;
  catch(handler) {
    CountingPromise.catches++;
    return super.catch(handler);
  }
}

test('a loaded client is shared and the reset handler is attached once', async () => {
  let loads = 0;
  CountingPromise.catches = 0;
  const get = cachedClient(() => { loads++; return CountingPromise.resolve({ name: 'client' }); });
  const first = await get();
  for (let i = 0; i < 5; i++) assert.equal(await get(), first);
  assert.equal(loads, 1);
  assert.equal(CountingPromise.catches, 1);
});

test('a failed load keeps its error for the caller and the next call retries', async () => {
  let loads = 0;
  const get = cachedClient(() => {
    loads++;
    if (loads === 1) {
      const error = new Error('no key');
      error.code = 'not_configured';
      return Promise.reject(error);
    }
    return Promise.resolve({ name: 'client' });
  });
  await assert.rejects(get(), { code: 'not_configured' });
  assert.deepEqual(await get(), { name: 'client' });
  assert.equal(loads, 2);
});
