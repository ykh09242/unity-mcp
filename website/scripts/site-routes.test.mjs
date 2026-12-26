import test from 'node:test';
import assert from 'node:assert/strict';
import { existsSync, readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import { fileURLToPath } from 'node:url';
import { load } from 'cheerio';

const siteDir = fileURLToPath(new URL('../', import.meta.url));
// Match --out-dir with WEBSITE_BUILD_DIR for custom production previews.
const buildDir = resolve(siteDir, process.env.WEBSITE_BUILD_DIR || 'build');
const notFound = load(readFileSync(resolve(buildDir, '404.html'), 'utf8'));
const homepage = load(readFileSync(resolve(buildDir, 'index.html'), 'utf8'));
const siteUrl = homepage('link[rel="canonical"]').attr('href');
assert.ok(siteUrl, 'the generated homepage must declare the site URL');

test('the published home page shows the selected release from the install guide', () => {
  const { tag } = JSON.parse(readFileSync(resolve(siteDir, 'current-stable-release.json'), 'utf8'));
  const install = load(readFileSync(resolve(buildDir, 'getting-started/install/index.html'), 'utf8'));
  const releaseUrl = `https://github.com/ykh09242/unity-mcp.git?path=/MCPForUnity#${tag}`;
  assert.equal(homepage('[class*="statusKey_"]').text(), 'RELEASE');
  assert.equal(homepage('[class*="statusValue_"]').text(), tag.slice('ykh09242-'.length));
  assert.equal(homepage('[class*="installChannel_"]').text(), 'RELEASE');
  assert.equal(homepage('code[class*="installUrl_"]').text(), releaseUrl);
  const guideExamples = install('main code').toArray().map((element) => install(element).text().trim());
  assert.ok(guideExamples.includes(releaseUrl));
  assert.ok(guideExamples.includes('#beta'), 'the install guide must retain the development channel');
});

const guideAnchors = [
  ['guides/cli', 'run-the-matching-cli'],
  ['getting-started/clients', 'manual-client-configuration'],
  ['reference/tools/testing/run_tests', 'run-specific-tests-by-full-name'],
];

for (const [route, anchor] of [
  ['search'],
  ['getting-started/install'],
  ['reference/tools'],
  ...guideAnchors,
]) {
  test(`published ${route}/ resolves directly to its server-rendered directory index`, () => {
    const path = resolve(buildDir, route, 'index.html');
    assert.ok(existsSync(path), `${route}/ needs an index.html on GitHub Pages`);
    const document = load(readFileSync(path, 'utf8'));
    assert.ok(document('h1').first().text().trim(), 'the route must contain its server-rendered heading');
    assert.notEqual(document('h1').first().text(), notFound('h1').first().text(), 'the route must not serve the 404 document');
    const canonical = document('link[rel="canonical"]').attr('href');
    assert.equal(canonical, new URL(`${route}/`, siteUrl).href);
    if (route === 'search') {
      assert.equal(document('input[type="search"][name="q"]').length, 1, 'direct search load must render the actual search page before hydration');
    }
    if (anchor) {
      assert.equal(document(`#${anchor}`).length, 1, 'the published heading anchor must be unique');
    }
  });
}

test('local search indexes the published CLI, MCP client, and test tool anchors', () => {
  const index = JSON.parse(readFileSync(resolve(buildDir, 'search-index.json'), 'utf8'));
  const documents = index.flatMap(({ documents }) => documents);
  for (const [route, anchor] of guideAnchors) {
    const url = new URL(`${route}/`, siteUrl).pathname;
    assert.ok(documents.some((entry) => entry.u === url && entry.h === `#${anchor}` && entry.t.trim()), `${url}#${anchor}`);
  }
});

test('the legacy game object page redirects to its deployed route', () => {
  const source = 'reference/tools/core/manage_gameobject';
  const target = 'reference/tools/legacy/manage_gameobject';
  const document = load(readFileSync(resolve(buildDir, source, 'index.html'), 'utf8'));
  const targetUrl = new URL(`${target}/`, siteUrl).pathname;
  assert.equal(document('link[rel="canonical"]').attr('href'), targetUrl);
  assert.equal(document('meta[http-equiv="refresh"]').attr('content'), `0; url=${targetUrl}`);
  assert.ok(existsSync(resolve(buildDir, target, 'index.html')));
});
