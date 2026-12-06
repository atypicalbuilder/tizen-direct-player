// feedRows must only produce rows the TV's RecommendationValidator (core/Api/Recommendations.cs) accepts,
// because one bad row makes the TV reject the whole push.
import assert from 'node:assert/strict';
import test from 'node:test';
import { buildRows, feedRows, rowSlug, toSetArgs } from '../recommendations-feed.mjs';

const SLUG = /^[a-z0-9][a-z0-9_-]{0,39}$/;
const IMDB = /^tt\d{5,10}$/;
const item = (id, extra = {}) => ({ id, type: 'movie', name: `Name ${id}`, ...extra });

const messyFeed = {
  generatedAt: '2026-11-30T04:00:00Z',
  rows: [
    { id: 'because-tt1234567-and-a-very-long-seed-name-that-goes-on', title: 'Because you watched X', items: [item('tt1234567')] },
    { id: 'Top Picks!', title: 'Top picks', items: [item('tt0000001'), item('tt1'), item('tt12345678901'), item('tt0000002')] },
    { id: 'top-picks', title: 'Duplicate after normalising', items: [item('tt0000003')] },
    { id: '---', title: 'No usable id', items: [item('tt0000004')] },
    { id: 'no-title', title: '   ', items: [item('tt0000005')] },
    {
      id: 'posters', title: 'Posters', items: [
        item('tt0000006', { poster: `https://img.example/${'a'.repeat(480)}.jpg` }),
        item('tt0000007', { poster: 'https://img.example/ok.jpg' }),
        item('tt0000008', { poster: 'ftp://img.example/x.jpg' }),
        item('tt0000009', { name: '   ' }),
      ],
    },
  ],
};

test('feedRows keeps only ids, titles and posters the TV accepts', () => {
  const rows = feedRows(messyFeed);
  assert.deepEqual(rows.map(row => row.id), ['because-tt1234567-and-a-very-long-seed-n', 'top-picks', 'posters']);
  for (const row of rows) {
    assert.match(row.id, SLUG);
    assert.ok(row.title.length > 0 && row.title.length <= 80);
    for (const entry of row.items) {
      assert.match(entry.id, IMDB);
      assert.ok(entry.name.length > 0);
      if (entry.poster !== undefined) assert.ok(entry.poster.length <= 500);
    }
  }
  assert.equal(new Set(rows.map(row => row.id)).size, rows.length);
  assert.deepEqual(rows[1].items.map(entry => entry.id), ['tt0000001', 'tt0000002']);   // tt1 and an 11-digit id are dropped
  const posters = Object.fromEntries(rows[2].items.map(entry => [entry.id, entry.poster]));
  assert.equal(posters.tt0000006, undefined);                                            // 500+ characters
  assert.equal(posters.tt0000007, 'https://img.example/ok.jpg');
  assert.equal(posters.tt0000008, undefined);                                            // not http(s)
  assert.equal(rows[2].items.find(entry => entry.id === 'tt0000009').name, 'tt0000009'); // blank name falls back to the id
});

test('rowSlug matches the TV slug rule', () => {
  assert.equal(rowSlug('For You'), 'for-you');
  assert.equal(rowSlug('_new__for_you_'), 'new__for_you');
  assert.equal(rowSlug('???'), '');
  assert.equal(rowSlug(undefined), '');
  assert.match(rowSlug('x'.repeat(60)), SLUG);
});

test('legacy cards drop posters longer than the TV allows', () => {
  const long = `https://img.example/${'p'.repeat(500)}.jpg`;
  const rows = buildRows({ items: [
    { id: 'tt0000011', type: 'movie', name: 'Long poster', poster: long, year: 2020 },
    { id: 'tt0000012', type: 'movie', name: 'Short poster', poster: 'https://img.example/s.jpg', year: 2020 },
  ] }, { now: new Date('2026-11-30T00:00:00Z') });
  const cards = Object.fromEntries(rows[0].items.map(entry => [entry.id, entry]));
  assert.equal(cards.tt0000011.poster, undefined);
  assert.equal(cards.tt0000012.poster, 'https://img.example/s.jpg');
});

test('legacy rows never repeat an item id', () => {
  const rows = buildRows({ items: [
    { id: 'tt0000021', type: 'movie', name: 'First', year: 2025 },
    { id: 'tt0000021', type: 'movie', name: 'Repeated', year: 2025 },
    { id: 'tt0000022', type: 'movie', name: 'Second', year: 2025 },
  ] }, { now: new Date('2026-11-30T00:00:00Z') });
  for (const row of rows) assert.equal(new Set(row.items.map(entry => entry.id)).size, row.items.length);
  assert.deepEqual(rows[0].items.map(entry => entry.name), ['First', 'Second']);
});

test('toSetArgs sends the cleaned rows', () => {
  const args = toSetArgs(messyFeed);
  assert.equal(args.rows.length, 3);
  assert.equal(args.generatedAt, messyFeed.generatedAt);
});
