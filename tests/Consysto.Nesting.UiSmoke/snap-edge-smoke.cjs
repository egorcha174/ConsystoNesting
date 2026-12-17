const fs = require('node:fs');
const assert = require('node:assert/strict');

const workspacePath = 'src/Consysto.Nesting.Desktop/Ui/workspace.js';
const htmlPath = 'src/Consysto.Nesting.Desktop/Ui/Workspace.html';
const source = fs.readFileSync(workspacePath, 'utf8');
const start = source.indexOf('  function findBestEdgeSnap(');
const end = source.indexOf('  function snapPoint(', start);
assert(start >= 0 && end > start, 'findBestEdgeSnap must remain a standalone pure geometry helper');
const functionSource = source.slice(start, end).trim();

function runSnap({ disabled = false, edgeEnabled = true, sheetGap = 8, rawDy = -3, sourceAngle = 0 } = {}) {
  const sheet = {
    placements: [
      { selected: false, minX: 0, maxX: 100, minY: 0, maxY: 100 },
      { selected: true, minX: 0, maxX: 100, minY: 112, maxY: 212 }
    ]
  };
  const angle = sourceAngle * Math.PI / 180;
  const len = 100;
  const edges = [
    { isG: false, outer: true, k: 'L', layer: 'CUT', pi: 0, x1: 0, y1: 100, x2: 100, y2: 100 },
    { isG: false, outer: true, k: 'L', layer: 'CUT', pi: 1, x1: 100, y1: 112, x2: 100 - Math.cos(angle) * len, y2: 112 - Math.sin(angle) * len }
  ];
  const state = {
    options: { snapToEdges: !disabled, cam: { outerKerfMm: 0.2 } },
    layout: { sheetGap },
    activeEdges: edges
  };
  const snapState = { master: true, edge: edgeEnabled };
  const interaction = { selBounds: { minX: 0, minY: 112, maxX: 100, maxY: 212 } };
  const fn = new Function('snapState', 'state', 'activeSheetObj', 'interaction', 'I18N', `return (${functionSource});`)(
    snapState, state, () => sheet, interaction, { t: key => key }
  );
  return fn(0, rawDy, { scale: 0.8 });
}

const snapped = runSnap();
assert(snapped, 'near parallel CUT edges should snap');
assert(Math.abs(snapped.dy - (-1)) < 1e-6, `expected safe 8 mm clearance correction of -1 mm, got ${snapped.dy}`);
assert(Math.abs(snapped.guide.y1 - 104) < 1e-6, 'guide must show the middle axis between the two raw edges');
assert(Math.abs(snapped.guide.y2 - 104) < 1e-6, 'guide must be one line for the overlapping segment');
assert.equal(runSnap({ disabled: true }), null, 'persistent settings must disable edge snapping');
assert.equal(runSnap({ edgeEnabled: false }), null, 'OSnap edge chip must disable edge snapping');
assert.equal(runSnap({ sourceAngle: 3 }), null, 'non-parallel contour segments must not snap');

function runUnequalContained({ movingLength = 260, fixedLength = 223, movingOffset = 0.59156, normalGap = 9.18, scale = 0.8 } = {}) {
  const targetX = 100;
  const movingX = targetX + normalGap;
  const sheet = {
    placements: [
      { selected: false, minX: 0, maxX: targetX, minY: 0, maxY: fixedLength },
      { selected: true, minX: movingX, maxX: movingX + 106, minY: movingOffset, maxY: movingOffset + movingLength }
    ]
  };
  const edges = [
    { isG: false, outer: true, k: 'L', layer: 'CUT', pi: 0, x1: targetX, y1: 0, x2: targetX, y2: fixedLength },
    { isG: false, outer: true, k: 'L', layer: 'CUT', pi: 1, x1: movingX, y1: movingOffset, x2: movingX, y2: movingOffset + movingLength }
  ];
  const state = {
    options: { snapToEdges: true, cam: { outerKerfMm: 0.2 } },
    layout: { sheetGap: 8 },
    activeEdges: edges
  };
  const snapState = { master: true, edge: true };
  const interaction = { selBounds: { minX: movingX, minY: movingOffset, maxX: movingX + 106, maxY: movingOffset + movingLength } };
  const fn = new Function('snapState', 'state', 'activeSheetObj', 'interaction', 'I18N', `return (${functionSource});`)(
    snapState, state, () => sheet, interaction, { t: key => key }
  );
  return fn(0, 0, { scale });
}

const livePair = runUnequalContained();
assert(livePair, 'the actual 260/223 mm vertical edge pair should snap');
assert(Math.abs(livePair.dx + 1.18) < 1e-6, `expected 1.18 mm normal correction to the 8 mm gap, got ${livePair.dx}`);
assert(Math.abs(livePair.dy + 0.59156) < 1e-6, `expected only the 0.59156 mm end correction, got ${livePair.dy}`);
const shorterContained = runUnequalContained({ movingLength: 223, fixedLength: 260 });
assert(shorterContained, 'shorter moving edge should snap inside a longer fixed edge');
assert(Math.abs(shorterContained.dy) < 1e-6, `an already-contained shorter edge must not be re-centred, got ${shorterContained.dy}`);
const html = fs.readFileSync(htmlPath, 'utf8');
assert(html.includes('data-snap="edge"'), 'OSnap menu must expose the edge-to-edge toggle');
assert(html.includes('id="chkSnapToEdges"'), 'Settings must expose the persistent edge-snap option');
assert(source.indexOf('var edgeSnap = findBestEdgeSnap') < source.indexOf('var gSnap = snapBoundsToGrid', source.indexOf('var edgeSnap = findBestEdgeSnap')),
  'edge snap must be evaluated before grid snap');

console.log('PASS edge snap: parallel CUT edges align at the current safe sheet clearance');
console.log('PASS edge snap: one mid-gap guide marks the common alignment axis');
console.log('PASS edge snap: persistent setting and OSnap chip disable the feature');
console.log('PASS edge snap: angled edges are ignored');
console.log('PASS edge snap: contour snapping has priority over grid snapping');
console.log('PASS edge snap: unequal edges preserve full overlap without unnecessary centre shift');
