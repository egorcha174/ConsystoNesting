(function () {
  'use strict';

  var state = null;
  var variantCache = new Map();
  var lastPartsRenderKey = '';
  var partSearchTerm = '';
  var view = { zoom: 1, panX: 0, panY: 0, spaceDown: false };

  var lastCanvasViewport = null;
  var interaction = {
    mode: 'none', // 'none' | 'drag' | 'box' | 'pan'
    startX: 0, startY: 0,
    curX: 0, curY: 0,
    dxMm: 0, dyMm: 0,
    dragValid: true,
    lastPreviewCheck: 0,
    additive: false
  };
  var freeRotate = {
    active: false,
    pivotX: 0, pivotY: 0,
    armAngleRad: 0,
    startArmAngleRad: 0,
    startMouseAngleRad: 0,
    deltaDeg: 0,
    shiftSnap: false,
    hoverPart: null,
    pendingCommit: false,
    pendingTimer: 0
  };
  var settingsDraft = { presets: [], palette: null, themeMode: 'system', language: 'auto' };
  var layerModalState = null;
  var confirmCallback = null;
  var drawTool = 'select';
  var drawLayer = 'CUT';
  var selectedGraphicId = null;
  var selectedGraphicSheetIndex = -1;
  var pendingTextPoint = null;
  var arcPoints = [];
  var measureState = { p1: null, p2: null, locked: false, circle: null, hoverCircle: null };
  var snapState = { master: true, edge: true, endpoint: true, midpoint: true, center: true, intersection: true };
  var activeSnap = null;
  var gridSnapGuide = null; // { gx, gy }
  var edgeSnapGuide = null; // alignment axis centred in the safe clearance between two contour edges
  var cadHover = null; // { tool, wx, wy, preview }
  var partDrag = null; // { active, partIndex, part, pathCut, pathEng, startX, startY, clientX, clientY, overCanvas, wx, wy }
  var suppressNextPartClick = false;
  var selectedContours = new Map();
  var hoveredContourKey = null;
  var camContourIndex = [];
  var simState = {
    active: false,
    playing: false,
    timeSec: 0,
    totalSec: 0,
    mul: 1,
    cutSpeedMmPerMin: 4000,
    rapidSpeedMmPerMin: 25000,
    steps: [],
    rafId: 0,
    lastTs: 0
  };

  var $ = function (id) { return document.getElementById(id); };
  var canvas = $('sheetCanvas');
  var ctx = canvas.getContext('2d');

  // ── Host Bridge ─────────────────────────────────────────────────
  function act(name, data) {
    Caramel.post('act', Object.assign({ act: name }, data || {}));
  }

  function setStatus(text) {
    var el = $('statusMessage');
    if (el) el.textContent = text || '';
  }

  function themeColors() {
    return {
      page: Caramel.color('page') || '#EFE7DA',
      panel: Caramel.color('panel') || '#FBF7F0',
      surface: Caramel.color('surface') || '#FFFFFF',
      sunk: Caramel.color('sunk') || '#F3ECE1',
      line: Caramel.color('line') || '#E8DCCB',
      lineStrong: Caramel.color('line-strong') || '#D9C8B1',
      ink: Caramel.color('ink') || '#3B3127',
      ink2: Caramel.color('ink-2') || '#7D6E5D',
      ink3: Caramel.color('ink-3') || '#A89887',
      accent: Caramel.color('accent') || '#D9893A',
      accentSoft: Caramel.color('accent-soft') || '#FBE8D2',
      accentInk: Caramel.color('accent-ink') || '#8A4F14',
      ok: Caramel.color('ok') || '#5E9470',
      okSoft: Caramel.color('ok-soft') || '#E4F0E6',
      err: Caramel.color('err') || '#C4573F',
      errSoft: Caramel.color('err-soft') || '#FBE6DF',
      sel: Caramel.color('sel') || '#4F86C6',
      selSoft: Caramel.color('sel-soft') || '#E3EDF8'
    };
  }

  function rebuildVariantPaths(variants, clearVariants) {
    if (clearVariants) variantCache.clear();
    if (!variants) return;
    for (var i = 0; i < variants.length; i++) {
      var v = variants[i];
      if (!v || !v.key) continue;
      variantCache.set(v.key, {
        w: v.w,
        h: v.h,
        cutPath: v.cut ? new Path2D(v.cut) : null,
        cutFillPath: v.cutFill ? new Path2D(v.cutFill) : null,
        engPath: v.eng ? new Path2D(v.eng) : null,
        numPath: v.num ? new Path2D(v.num) : null
      });
    }
  }

  // ── Coordinate Projection ───────────────────────────────────────
  function getCanvasMetrics() {
    var rect = canvas.parentElement.getBoundingClientRect();
    var w = Math.max(100, rect.width);
    var h = Math.max(100, rect.height);
    var l = state ? state.layout : null;
    var sw = l ? Math.max(1, l.sheetWidth) : 3000;
    var sh = l ? Math.max(1, l.sheetHeight) : 1500;
    var padX = 48;
    var padTop = 36;
    var padBottom = 64;
    var baseScale = Math.min((w - padX) / sw, (h - padTop - padBottom) / sh);
    var scale = Math.max(0.01, baseScale * view.zoom);
    var ox = (w - sw * baseScale) / 2 + view.panX;
    var oy = padTop + (h - padTop - padBottom - sh * baseScale) / 2 + view.panY;
    return { w: w, h: h, sw: sw, sh: sh, scale: scale, ox: ox, oy: oy, baseScale: baseScale };
  }

  function screenToWorld(sx, sy, m) {
    m = m || getCanvasMetrics();
    return {
      x: (sx - m.ox) / m.scale,
      y: m.sh - (sy - m.oy) / m.scale
    };
  }

  function worldToScreen(wx, wy, m) {
    m = m || getCanvasMetrics();
    return {
      x: m.ox + wx * m.scale,
      y: m.oy + (m.sh - wy) * m.scale
    };
  }

  function fitSheet() {
    view.zoom = 1;
    view.panX = 0;
    view.panY = 0;
    drawCanvas();
  }

  function fitSelection() {
    var sheet = activeSheetObj();
    if (!sheet) { fitSheet(); return; }
    var sel = sheet.placements.filter(function (p) { return p.selected; });
    if (sel.length === 0) { fitSheet(); return; }
    var minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
    for (var i = 0; i < sel.length; i++) {
      minX = Math.min(minX, sel[i].minX);
      minY = Math.min(minY, sel[i].minY);
      maxX = Math.max(maxX, sel[i].maxX);
      maxY = Math.max(maxY, sel[i].maxY);
    }
    var m = getCanvasMetrics();
    var padFactor = 0.8;
    var bw = Math.max(10, maxX - minX), bh = Math.max(10, maxY - minY);
    var targetZoom = Math.min((m.w * padFactor) / bw, ((m.h - 60) * padFactor) / bh) / m.baseScale;
    view.zoom = Math.max(0.4, Math.min(25, targetZoom));
    var newScale = m.baseScale * view.zoom;
    var cx = (minX + maxX) / 2, cy = (minY + maxY) / 2;
    var baseOx = (m.w - m.sw * m.baseScale) / 2;
    var baseOy = 36 + (m.h - 36 - 64 - m.sh * m.baseScale) / 2;
    view.panX = m.w / 2 - (baseOx + cx * newScale);
    view.panY = (m.h - 28) / 2 - (baseOy + (m.sh - cy) * newScale);
    drawCanvas();
  }

  function getGridStepMm() {
    var l = state ? state.layout : null;
    var o = state ? state.options : null;
    var baseStep = (l && l.sheetGap > 0) ? l.sheetGap : 8;
    var mult = Math.max(1, Math.min(50, (o && o.gridMultiple) ? o.gridMultiple : 5));
    var origin = (l && l.sheetMargin >= 0) ? l.sheetMargin : 10;
    return { baseStep: baseStep, multiple: mult, step: baseStep * mult, originX: origin, originY: origin };
  }

  function snapBoundsToGrid(minX, minY, maxX, maxY, m, altKey, shiftKey) {
    if (altKey || !state || !state.options || state.options.showGrid === false || state.options.snapToGrid === false) {
      return { dx: 0, dy: 0, gx: null, gy: null };
    }
    var gs = getGridStepMm();
    var useMinor = shiftKey || (gs.baseStep * m.scale >= 12);
    var unit = useMinor ? gs.baseStep : gs.step;
    if (!(unit > 1e-3)) return { dx: 0, dy: 0, gx: null, gy: null };
    var tolMm = Math.min(unit * 0.48, Math.max(1.5, 10 / m.scale));

    function nearestLine(val, origin, step) {
      var idx = Math.round((val - origin) / step);
      var line = origin + idx * step;
      return { delta: line - val, line: line };
    }

    var bestDx = 0, bestGx = null, bestAbsX = tolMm + 1e-6;
    var candsX = [nearestLine(minX, gs.originX, gs.step), nearestLine(maxX, gs.originX, gs.step)];
    if (useMinor && gs.multiple > 1) {
      candsX.push(nearestLine(minX, gs.originX, gs.baseStep));
      candsX.push(nearestLine(maxX, gs.originX, gs.baseStep));
    }
    for (var ix = 0; ix < candsX.length; ix++) {
      var ax = Math.abs(candsX[ix].delta);
      if (ax <= tolMm && ax < bestAbsX - 1e-6) {
        bestAbsX = ax; bestDx = candsX[ix].delta; bestGx = candsX[ix].line;
      }
    }

    var bestDy = 0, bestGy = null, bestAbsY = tolMm + 1e-6;
    var candsY = [nearestLine(minY, gs.originY, gs.step), nearestLine(maxY, gs.originY, gs.step)];
    if (useMinor && gs.multiple > 1) {
      candsY.push(nearestLine(minY, gs.originY, gs.baseStep));
      candsY.push(nearestLine(maxY, gs.originY, gs.baseStep));
    }
    for (var iy = 0; iy < candsY.length; iy++) {
      var ay = Math.abs(candsY[iy].delta);
      if (ay <= tolMm && ay < bestAbsY - 1e-6) {
        bestAbsY = ay; bestDy = candsY[iy].delta; bestGy = candsY[iy].line;
      }
    }

    return { dx: bestDx, dy: bestDy, gx: bestGx, gy: bestGy };
  }

  function activeSheetObj() {
    if (!state || !state.sheets || state.sheets.length === 0) return null;
    var idx = Math.max(0, Math.min(state.layout.activeSheet || 0, state.sheets.length - 1));
    return state.sheets[idx];
  }

  // ── Canvas Rendering ────────────────────────────────────────────
  function resizeCanvas() {
    var wrap = canvas.parentElement;
    var dpr = window.devicePixelRatio || 1;
    var cw = Math.max(1, Math.floor(wrap.clientWidth));
    var ch = Math.max(1, Math.floor(wrap.clientHeight));
    if (lastCanvasViewport && (lastCanvasViewport.width !== cw || lastCanvasViewport.height !== ch)) {
      var layout = state && state.layout;
      var sw = layout ? Math.max(1, layout.sheetWidth) : 3000;
      var sh = layout ? Math.max(1, layout.sheetHeight) : 1500;
      var oldScale = Math.min((lastCanvasViewport.width - 48) / sw,
        (lastCanvasViewport.height - 36 - 64) / sh);
      var newScale = Math.min((cw - 48) / sw, (ch - 36 - 64) / sh);
      if (oldScale > 0 && newScale > 0 && Number.isFinite(oldScale) && Number.isFinite(newScale)) {
        // Keep the same sheet point under the viewport center after a responsive resize.
        var scaleRatio = newScale / oldScale;
        view.panX *= scaleRatio;
        view.panY *= scaleRatio;
      }
    }
    lastCanvasViewport = { width: cw, height: ch };
    if (canvas.width !== Math.floor(cw * dpr) || canvas.height !== Math.floor(ch * dpr)) {
      canvas.width = Math.floor(cw * dpr);
      canvas.height = Math.floor(ch * dpr);
    }
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  }

  function drawCanvas() {
    resizeCanvas();
    var c = themeColors();
    var m = getCanvasMetrics();

    ctx.fillStyle = c.page;
    ctx.fillRect(0, 0, m.w, m.h);

    var l = state ? state.layout : null;
    if (!l || (!l.hasLayout && (!state.parts || state.parts.length === 0))) {
      return;
    }

    var sheet = activeSheetObj();
    var sw = m.sw, sh = m.sh, margin = l ? l.sheetMargin : 10;

    // Sheet shadow + surface card
    ctx.save();
    ctx.translate(m.ox, m.oy);
    ctx.scale(m.scale, m.scale);

    ctx.shadowColor = 'rgba(0,0,0,0.12)';
    ctx.shadowBlur = 14 / m.scale;
    ctx.shadowOffsetY = 3 / m.scale;
    ctx.fillStyle = c.surface;
    ctx.fillRect(0, 0, sw, sh);
    ctx.restore();

    ctx.save();
    ctx.translate(m.ox, m.oy);
    ctx.scale(m.scale, m.scale);

    // Outer sheet border
    ctx.strokeStyle = c.lineStrong;
    ctx.lineWidth = 1.2 / m.scale;
    ctx.strokeRect(0, 0, sw, sh);

    // Configurable coordinate grid (multiple of part gap, anchored at usable margin)
    if (!(state && state.options && state.options.showGrid === false)) {
      var gridInfo = getGridStepMm();
      var majorStep = gridInfo.step;
      while (majorStep * m.scale < 12 && majorStep < Math.max(sw, sh)) majorStep *= 2;
      var ox0 = gridInfo.originX, oy0 = gridInfo.originY;
      ctx.save();
      ctx.beginPath();
      ctx.rect(0, 0, sw, sh);
      ctx.clip();
      // Minor sub-grid at 1x gap when zoomed in enough
      if (gridInfo.multiple > 1 && gridInfo.baseStep * m.scale >= 12) {
        ctx.strokeStyle = c.line;
        ctx.globalAlpha = 0.36;
        ctx.lineWidth = 0.65 / m.scale;
        ctx.beginPath();
        var startMinX = ox0 - Math.floor(ox0 / gridInfo.baseStep) * gridInfo.baseStep;
        var startMinY = oy0 - Math.floor(oy0 / gridInfo.baseStep) * gridInfo.baseStep;
        for (var mnx = startMinX; mnx <= sw; mnx += gridInfo.baseStep) {
          ctx.moveTo(mnx, 0); ctx.lineTo(mnx, sh);
        }
        for (var mny = startMinY; mny <= sh; mny += gridInfo.baseStep) {
          ctx.moveTo(0, sh - mny); ctx.lineTo(sw, sh - mny);
        }
        ctx.stroke();
      }
      // Major grid lines
      ctx.strokeStyle = c.lineStrong;
      ctx.globalAlpha = 0.45;
      ctx.lineWidth = 0.85 / m.scale;
      ctx.beginPath();
      var startMajX = ox0 - Math.floor(ox0 / majorStep) * majorStep;
      var startMajY = oy0 - Math.floor(oy0 / majorStep) * majorStep;
      for (var gx = startMajX; gx <= sw; gx += majorStep) {
        ctx.moveTo(gx, 0); ctx.lineTo(gx, sh);
      }
      for (var gy = startMajY; gy <= sh; gy += majorStep) {
        ctx.moveTo(0, sh - gy); ctx.lineTo(sw, sh - gy);
      }
      ctx.stroke();
      // Active magnetic grid snap guide lines & node marker
      if (gridSnapGuide && (gridSnapGuide.gx !== null || gridSnapGuide.gy !== null)) {
        ctx.globalAlpha = 0.9;
        ctx.strokeStyle = c.ok;
        ctx.lineWidth = 1.4 / m.scale;
        ctx.setLineDash([5 / m.scale, 4 / m.scale]);
        ctx.beginPath();
        if (gridSnapGuide.gx !== null) {
          ctx.moveTo(gridSnapGuide.gx, 0); ctx.lineTo(gridSnapGuide.gx, sh);
        }
        if (gridSnapGuide.gy !== null) {
          ctx.moveTo(0, sh - gridSnapGuide.gy); ctx.lineTo(sw, sh - gridSnapGuide.gy);
        }
        ctx.stroke();
        ctx.setLineDash([]);
        if (gridSnapGuide.gx !== null && gridSnapGuide.gy !== null) {
          var nr = 4.2 / m.scale;
          ctx.fillStyle = c.surface;
          ctx.lineWidth = 1.8 / m.scale;
          ctx.beginPath();
          ctx.arc(gridSnapGuide.gx, sh - gridSnapGuide.gy, nr, 0, Math.PI * 2);
          ctx.fill();
          ctx.stroke();
        }
      }
      ctx.restore();
    }

    // Usable margin box
    if (margin > 0) {
      ctx.save();
      ctx.setLineDash([6 / m.scale, 5 / m.scale]);
      ctx.strokeStyle = c.line;
      ctx.lineWidth = 1 / m.scale;
      ctx.strokeRect(margin, margin, Math.max(0, sw - 2 * margin), Math.max(0, sh - 2 * margin));
      ctx.restore();
    }

    // Draw placements
    var colorByPart = state && state.options && state.options.colorByPart;
    var partsArr = state ? state.parts : [];
    var camPreviewForCoedge = state && state.camPreview ? state.camPreview : null;
    var coedgePlacementSet = new Set(camPreviewForCoedge && Array.isArray(camPreviewForCoedge.coedgePlacementIndices)
      ? camPreviewForCoedge.coedgePlacementIndices : []);
    if (sheet && sheet.placements) {
      for (var i = 0; i < sheet.placements.length; i++) {
        var pl = sheet.placements[i];
        var variant = variantCache.get(pl.variant);
        if (!variant) continue;

        var activeDrag = interaction.mode === 'drag' && pl.selected;
        var activeFreeRot = freeRotate.active && pl.selected &&
          (interaction.mode === 'freeRotateArm' || freeRotate.pendingCommit) &&
          Math.abs(freeRotate.deltaDeg) > 1e-4;
        var dx = activeDrag ? interaction.dxMm : 0;
        var dy = activeDrag ? interaction.dyMm : 0;
        var problem = pl.problem || pl.conflict || (activeDrag && !interaction.dragValid);

        ctx.save();
        if (activeFreeRot) {
          ctx.translate(freeRotate.pivotX, sh - freeRotate.pivotY);
          ctx.rotate(-freeRotate.deltaDeg * Math.PI / 180);
          ctx.translate(pl.x - freeRotate.pivotX, freeRotate.pivotY - pl.y);
        } else {
          ctx.translate(pl.x + dx, sh - (pl.y + dy));
        }

        if (variant.cutPath) {
          if (variant.cutFillPath) {
            if (colorByPart && pl.partIndex >= 0 && partsArr[pl.partIndex]) {
              ctx.fillStyle = partsArr[pl.partIndex].fillColor;
              ctx.fill(variant.cutFillPath, 'evenodd');
            } else if (pl.selected) {
              ctx.fillStyle = activeDrag && !interaction.dragValid ? c.errSoft : c.selSoft;
              ctx.globalAlpha = 0.55;
              ctx.fill(variant.cutFillPath, 'evenodd');
              ctx.globalAlpha = 1;
            } else if (pl.proposalChanged) {
              ctx.fillStyle = c.selSoft;
              ctx.globalAlpha = 0.45;
              ctx.fill(variant.cutFillPath, 'evenodd');
              ctx.globalAlpha = 1;
            } else {
              ctx.fillStyle = c.panel;
              ctx.globalAlpha = 0.75;
              ctx.fill(variant.cutFillPath, 'evenodd');
              ctx.globalAlpha = 1;
            }
          }

          var strokeColor = c.ink;
          var lw = 1.25;
          if (activeDrag) {
            strokeColor = interaction.dragValid ? c.sel : c.err;
            lw = 2.4;
          } else if (problem) {
            strokeColor = c.err;
            lw = 2.2;
          } else if (pl.selected) {
            strokeColor = c.accent;
            lw = 2.0;
          } else if (pl.proposalChanged) {
            strokeColor = c.accent;
            lw = 2.0;
          } else if (colorByPart && pl.partIndex >= 0 && partsArr[pl.partIndex]) {
            strokeColor = partsArr[pl.partIndex].color;
          }
          ctx.strokeStyle = strokeColor;
          ctx.lineWidth = lw / m.scale;
          ctx.lineJoin = 'round';
          ctx.lineCap = 'round';
          if (!coedgePlacementSet.has(i)) ctx.stroke(variant.cutPath);
        }

        if (variant.engPath) {
          ctx.strokeStyle = c.accentInk;
          ctx.lineWidth = 1.0 / m.scale;
          ctx.stroke(variant.engPath);
        }
        if (variant.numPath) {
          ctx.strokeStyle = c.accentInk;
          ctx.lineWidth = 1.4 / m.scale;
          ctx.lineJoin = 'round';
          ctx.lineCap = 'round';
          ctx.stroke(variant.numPath);
        }
        ctx.restore();
      }

      // Labels for selected placements (drawn on top so never occluded)
      for (var j = 0; j < sheet.placements.length; j++) {
        var sp = sheet.placements[j];
        if (!sp.selected) continue;
        var sdx = interaction.mode === 'drag' ? interaction.dxMm : 0;
        var sdy = interaction.mode === 'drag' ? interaction.dyMm : 0;
        var sx = m.ox + (sp.minX + sdx) * m.scale;
        var sy = m.oy + (sh - (sp.maxY + sdy)) * m.scale;
        var label = sp.name + ' · ' + sp.rot + '°';
        ctx.save();
        ctx.setTransform(window.devicePixelRatio || 1, 0, 0, window.devicePixelRatio || 1, 0, 0);
        ctx.font = '600 11px "Segoe UI Variable Text","Segoe UI",sans-serif';
        var tw = ctx.measureText(label).width;
        var lx = Math.max(8, sx);
        var ly = Math.max(26, sy - 6);
        ctx.fillStyle = sp.problem || sp.conflict ? c.errSoft : c.surface;
        ctx.strokeStyle = sp.problem || sp.conflict ? c.err : c.accent;
        ctx.lineWidth = 1;
        roundRect(ctx, lx - 5, ly - 15, Math.min(tw + 10, 220), 18, 6);
        ctx.fill();
        ctx.stroke();
        ctx.fillStyle = sp.problem || sp.conflict ? c.err : c.ink;
        ctx.textBaseline = 'middle';
        ctx.fillText(label, lx, ly - 6, 210);
        ctx.restore();
      }
    }
    // Combined group frames (when placements share a groupId)
    if (sheet && sheet.placements && sheet.placements.length > 0) {
      var groupBoxes = {};
      for (var gpi = 0; gpi < sheet.placements.length; gpi++) {
        var gpl = sheet.placements[gpi];
        if (!gpl.groupId) continue;
        var gActiveDrag = interaction.mode === 'drag' && gpl.selected;
        var gdx = gActiveDrag ? interaction.dxMm : 0;
        var gdy = gActiveDrag ? interaction.dyMm : 0;
        var gb = groupBoxes[gpl.groupId];
        if (!gb) {
          gb = { minX: gpl.minX + gdx, minY: gpl.minY + gdy, maxX: gpl.maxX + gdx, maxY: gpl.maxY + gdy, count: 1, selected: !!gpl.selected };
          groupBoxes[gpl.groupId] = gb;
        } else {
          gb.minX = Math.min(gb.minX, gpl.minX + gdx);
          gb.minY = Math.min(gb.minY, gpl.minY + gdy);
          gb.maxX = Math.max(gb.maxX, gpl.maxX + gdx);
          gb.maxY = Math.max(gb.maxY, gpl.maxY + gdy);
          gb.count++;
          if (gpl.selected) gb.selected = true;
        }
      }
      var gKeys = Object.keys(groupBoxes);
      for (var gki = 0; gki < gKeys.length; gki++) {
        var box = groupBoxes[gKeys[gki]];
        if (box.count < 2) continue;
        var padG = 2.0;
        ctx.save();
        ctx.strokeStyle = box.selected ? c.accent : c.ink3;
        ctx.lineWidth = (box.selected ? 1.6 : 1.1) / m.scale;
        ctx.setLineDash([6 / m.scale, 3 / m.scale]);
        ctx.strokeRect(box.minX - padG, sh - (box.maxY + padG), (box.maxX - box.minX) + padG * 2, (box.maxY - box.minY) + padG * 2);
        ctx.restore();
      }
    }

    // Laser CAM Trajectory, Contour Direction Arrows, Lead-In/Out, Microjoints & Cut Sequence Overlay
    var camCfg = (state && state.options && state.options.cam) ? state.options.cam : null;
    var showCamOverlay = !!(camCfg && camCfg.showOverlay);
    var showMj = showCamOverlay || drawTool === 'microjoint';
    if (state && state.camPreview) {
      var cp = state.camPreview;
      // Coedge placements are rendered from their real prepared CAM contours below;
      // do not overlay their original per-part outlines (those are not the shared cut path).
      if (coedgePlacementSet.size > 0 && Array.isArray(cp.paths)) {
        ctx.save();
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        for (var cpiCo = 0; cpiCo < cp.paths.length; cpiCo++) {
          var coPath = cp.paths[cpiCo];
          if (coPath.pi == null || !coedgePlacementSet.has(coPath.pi) || !coPath.pts || coPath.pts.length < 4) continue;
          ctx.beginPath();
          ctx.moveTo(coPath.pts[0], sh - coPath.pts[1]);
          for (var cpk = 2; cpk + 1 < coPath.pts.length; cpk += 2)
            ctx.lineTo(coPath.pts[cpk], sh - coPath.pts[cpk + 1]);
          if (coPath.closed) ctx.closePath();
          ctx.strokeStyle = coPath.kind === 'coedge' ? '#2B8A3E' : (coPath.kind === 'engrave' ? '#AE3EC9' : c.ink);
          ctx.lineWidth = (coPath.kind === 'coedge' ? 1.7 : 1.25) / m.scale;
          ctx.stroke();
        }
        ctx.restore();
      }
      // Actual kerf-compensated contours are shown whenever compensation is enabled,
      // independently of the optional CAM direction/rapid overlay.
      if (Array.isArray(cp.kerfPaths) && cp.kerfPaths.length > 0) {
        ctx.save();
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        ctx.setLineDash([4 / m.scale, 2.5 / m.scale]);
        ctx.lineWidth = 1.7 / m.scale;
        for (var kpi = 0; kpi < cp.kerfPaths.length; kpi++) {
          var kp = cp.kerfPaths[kpi];
          if (!kp.pts || kp.pts.length < 4) continue;
          if (!kp.coedge && !(camCfg && camCfg.enableKerf)) continue;
          ctx.strokeStyle = kp.coedge ? '#2B8A3E' : (kp.outer ? '#F08C00' : '#7950F2');
          ctx.beginPath();
          ctx.moveTo(kp.pts[0], sh - kp.pts[1]);
          for (var kpj = 2; kpj + 1 < kp.pts.length; kpj += 2)
            ctx.lineTo(kp.pts[kpj], sh - kp.pts[kpj + 1]);
          if (kp.closed !== false) ctx.closePath();
          ctx.stroke();
        }
        ctx.restore();
      }
      // Rapid travel path with directional arrows
      if (showCamOverlay && Array.isArray(cp.rapid) && cp.rapid.length >= 2) {
        ctx.save();
        ctx.strokeStyle = c.accent;
        ctx.globalAlpha = 0.65;
        ctx.lineWidth = 1.25 / m.scale;
        ctx.setLineDash([6 / m.scale, 4 / m.scale]);
        ctx.beginPath();
        for (var rpi = 0; rpi < cp.rapid.length; rpi++) {
          var rpt = cp.rapid[rpi];
          if (rpi === 0) ctx.moveTo(rpt.x, sh - rpt.y);
          else ctx.lineTo(rpt.x, sh - rpt.y);
        }
        ctx.stroke();
        ctx.setLineDash([]);
        // Arrowheads at segment midpoints
        ctx.fillStyle = c.accent;
        for (var rai = 0; rai < cp.rapid.length - 1; rai++) {
          var ra0 = cp.rapid[rai], ra1 = cp.rapid[rai + 1];
          var rdx = ra1.x - ra0.x, rdy = (sh - ra1.y) - (sh - ra0.y);
          var rlen = Math.hypot(rdx, rdy);
          if (rlen * m.scale < 28) continue;
          var amx = ra0.x + rdx * 0.55, amy = (sh - ra0.y) + rdy * 0.55;
          var aAng = Math.atan2(rdy, rdx), aSz = 5.5 / m.scale;
          ctx.beginPath();
          ctx.moveTo(amx + Math.cos(aAng) * aSz, amy + Math.sin(aAng) * aSz);
          ctx.lineTo(amx + Math.cos(aAng + 2.5) * aSz, amy + Math.sin(aAng + 2.5) * aSz);
          ctx.lineTo(amx + Math.cos(aAng - 2.5) * aSz, amy + Math.sin(aAng - 2.5) * aSz);
          ctx.closePath();
          ctx.fill();
        }
        ctx.restore();
      }
      // Contour cutting direction arrows along every part contour
      if (showCamOverlay && Array.isArray(cp.paths)) {
        ctx.save();
        var cArrowSz = 5.0 / m.scale;
        for (var cpi = 0; cpi < cp.paths.length; cpi++) {
          var cpItem = cp.paths[cpi];
          var pts = cpItem.pts;
          if (!pts || pts.length < 4) continue;
          ctx.fillStyle = cpItem.kind === 'engrave' ? '#AE3EC9' : (cpItem.kind === 'coedge' ? '#2B8A3E' : '#0B7285');
          var accScreenLen = 0;
          var nextArrowAt = 18;
          for (var si = 0; si + 3 < pts.length; si += 2) {
            var sx0 = pts[si], sy0 = sh - pts[si + 1];
            var sx1 = pts[si + 2], sy1 = sh - pts[si + 3];
            var sdx = sx1 - sx0, sdy = sy1 - sy0;
            var segLenWorld = Math.hypot(sdx, sdy);
            var segLenPx = segLenWorld * m.scale;
            if (segLenPx < 1) continue;
            if (accScreenLen + segLenPx >= nextArrowAt) {
              var frac = Math.max(0.15, Math.min(0.85, (nextArrowAt - accScreenLen) / segLenPx));
              var ax = sx0 + sdx * frac, ay = sy0 + sdy * frac;
              var ang = Math.atan2(sdy, sdx);
              ctx.beginPath();
              ctx.moveTo(ax + Math.cos(ang) * cArrowSz, ay + Math.sin(ang) * cArrowSz);
              ctx.lineTo(ax + Math.cos(ang + 2.5) * cArrowSz, ay + Math.sin(ang + 2.5) * cArrowSz);
              ctx.lineTo(ax + Math.cos(ang - 2.5) * cArrowSz, ay + Math.sin(ang - 2.5) * cArrowSz);
              ctx.closePath();
              ctx.fill();
              nextArrowAt = accScreenLen + segLenPx + 110;
            }
            accScreenLen += segLenPx;
          }
        }
        ctx.restore();
      }
      // Contour selection highlight (in contour mode)
      if (drawTool === 'contour' && camContourIndex.length > 0) {
        ctx.save();
        ctx.lineJoin = 'round';
        ctx.lineCap = 'round';
        for (var ciIdx = 0; ciIdx < camContourIndex.length; ciIdx++) {
          var cItem = camContourIndex[ciIdx];
          var cPts = cItem.pts;
          if (!cPts || cPts.length < 4) continue;
          var isSelC = selectedContours.has(cItem.key);
          var isHovC = hoveredContourKey === cItem.key;
          ctx.beginPath();
          ctx.moveTo(cPts[0], sh - cPts[1]);
          for (var cpi2 = 2; cpi2 + 1 < cPts.length; cpi2 += 2) {
            ctx.lineTo(cPts[cpi2], sh - cPts[cpi2 + 1]);
          }
          ctx.closePath();
          if (isSelC) {
            ctx.strokeStyle = 'rgba(255,255,255,0.92)';
            ctx.lineWidth = 5.5 / m.scale;
            ctx.stroke();
            ctx.strokeStyle = '#E8590C';
            ctx.lineWidth = 3.2 / m.scale;
            ctx.stroke();
          } else if (isHovC) {
            ctx.strokeStyle = cItem.outer ? '#40C057' : '#339AF0';
            ctx.lineWidth = 3.2 / m.scale;
            ctx.stroke();
          } else {
            ctx.strokeStyle = cItem.outer ? '#2B8A3E' : '#1971C2';
            ctx.lineWidth = 1.8 / m.scale;
            ctx.stroke();
          }
        }
        ctx.restore();
      }
      // Lead-in vectors
      if ((showCamOverlay || drawTool === 'contour') && Array.isArray(cp.leads)) {
        ctx.save();
        for (var ldi = 0; ldi < cp.leads.length; ldi++) {
          var ld = cp.leads[ldi];
          var ldKey = (ld.pi != null && ld.ci != null && ld.pi >= 0 && ld.ci >= 0) ? (ld.pi + ':' + ld.ci) : '';
          var isSelLead = drawTool === 'contour' && ldKey && selectedContours.has(ldKey);
          var lx0 = ld.px, ly0 = sh - ld.py;
          var lx1 = ld.ex, ly1 = sh - ld.ey;
          ctx.strokeStyle = isSelLead ? '#E8590C' : '#D9480F';
          ctx.fillStyle = isSelLead ? '#E8590C' : '#D9480F';
          ctx.lineWidth = (isSelLead ? 2.6 : 1.6) / m.scale;
          ctx.beginPath();
          ctx.moveTo(lx0, ly0);
          ctx.lineTo(lx1, ly1);
          ctx.stroke();
          ctx.beginPath();
          ctx.arc(lx0, ly0, Math.max(0.8, (isSelLead ? 3.5 : 2.5) / m.scale), 0, Math.PI * 2);
          ctx.fill();
          if (isSelLead || drawTool === 'contour') {
            var ldx = lx1 - lx0, ldy = ly1 - ly0;
            var llen = Math.hypot(ldx, ldy);
            if (llen > 1e-4) {
              var lAng = Math.atan2(ldy, ldx);
              var lHead = Math.min(llen * 0.65, (isSelLead ? 7.0 : 5.0) / m.scale);
              ctx.beginPath();
              ctx.moveTo(lx1, ly1);
              ctx.lineTo(lx1 - Math.cos(lAng - 0.45) * lHead, ly1 - Math.sin(lAng - 0.45) * lHead);
              ctx.lineTo(lx1 - Math.cos(lAng + 0.45) * lHead, ly1 - Math.sin(lAng + 0.45) * lHead);
              ctx.closePath();
              ctx.fill();
            }
          }
        }
        ctx.restore();
      }
      // Microjoint markers
      if (showMj && Array.isArray(cp.microjoints)) {
        ctx.save();
        ctx.fillStyle = '#0B7285';
        ctx.strokeStyle = c.surface;
        ctx.lineWidth = 1.2 / m.scale;
        var mjR = Math.max(1.2, 3.8 / m.scale);
        for (var mji = 0; mji < cp.microjoints.length; mji++) {
          var mj = cp.microjoints[mji];
          var mjx = mj.x, mjy = sh - mj.y;
          ctx.beginPath();
          ctx.moveTo(mjx, mjy - mjR);
          ctx.lineTo(mjx + mjR, mjy);
          ctx.lineTo(mjx, mjy + mjR);
          ctx.lineTo(mjx - mjR, mjy);
          ctx.closePath();
          ctx.fill();
          ctx.stroke();
        }
        ctx.restore();
      }
    }

    // Active Laser Cutting Simulation Overlay (cut progress + laser head)
    if (simState.active) {
      drawSimOverlay(ctx, m, sh);
    }

    // Cut sequence badges (#1, #2, ...) on placements when CAM overlay is active
    if (showCamOverlay && sheet && sheet.placements) {
      ctx.save();
      for (var coi = 0; coi < sheet.placements.length; coi++) {
        var coPl = sheet.placements[coi];
        var coCx = (coPl.minX + coPl.maxX) * 0.5;
        var coCy = sh - (coPl.minY + coPl.maxY) * 0.5;
        var badgeTxt = '#' + (coPl.cutOrder || (coi + 1));
        var fs = 10.5 / m.scale;
        ctx.font = '700 ' + fs + 'px "Segoe UI Variable Text","Segoe UI",sans-serif';
        var btw = ctx.measureText(badgeTxt).width + 8 / m.scale;
        var bth = 15 / m.scale;
        ctx.fillStyle = c.accent;
        ctx.strokeStyle = c.surface;
        ctx.lineWidth = 1.2 / m.scale;
        roundRect(ctx, coCx - btw * 0.5, coCy - bth * 0.5, btw, bth, 4 / m.scale);
        ctx.fill();
        ctx.stroke();
        ctx.fillStyle = '#FFFFFF';
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(badgeTxt, coCx, coCy + 0.5 / m.scale);
      }
      ctx.restore();
    }

    // Highlight disjoint reusable rectangular remnants (exterior, pockets, and frame windows) above placements.
    var showRemOn = !(state && state.options && state.options.showRemnants === false);
    if (showRemOn && sheet && Array.isArray(sheet.remnants)) {
      var cutRemOn = !(state && state.options && state.options.cutRemnants === false);
      for (var ri = 0; ri < sheet.remnants.length; ri++) {
        var rem = sheet.remnants[ri];
        var rx = rem.x, ry = sh - (rem.y + rem.height), rw = rem.width, rh = rem.height;
        ctx.save();
        ctx.fillStyle = c.okSoft;
        ctx.globalAlpha = cutRemOn ? 0.34 : 0.20;
        ctx.fillRect(rx, ry, rw, rh);
        ctx.globalAlpha = cutRemOn ? 0.95 : 0.55;
        ctx.strokeStyle = c.ok;
        if (!cutRemOn) ctx.setLineDash([5 / m.scale, 4 / m.scale]);
        ctx.lineWidth = (cutRemOn ? 1.5 : 1.0) / m.scale;
        ctx.strokeRect(rx, ry, rw, rh);
        ctx.restore();
        var remLabel = rem.label || ('№' + (rem.number || (ri + 1)) + ' · ' + Math.round(rw) + ' × ' + Math.round(rh));
        var verticalLbl = rh > rw * 1.35;
        var longPx = (verticalLbl ? rh : rw) * m.scale;
        var shortPx = (verticalLbl ? rw : rh) * m.scale;
        if (longPx > 56 && shortPx > 20) {
          ctx.save();
          ctx.translate(rx + rw / 2, ry + rh / 2);
          if (verticalLbl) ctx.rotate(-Math.PI / 2);
          ctx.fillStyle = c.ok;
          var fontPx = Math.max(9.5, Math.min(12.5, shortPx * 0.34, longPx / Math.max(8, remLabel.length * 0.65)));
          ctx.font = '600 ' + (fontPx / m.scale) + 'px "Segoe UI Variable Text","Segoe UI",sans-serif';
          ctx.textAlign = 'center';
          ctx.textBaseline = 'middle';
          ctx.fillText(remLabel, 0, 0);
          ctx.restore();
        }
      }
    }
    ctx.restore();

    // Free sheet graphics (CUT / ENGRAVE)
    ctx.save(); ctx.translate(m.ox, m.oy); ctx.scale(m.scale, m.scale);
    if (sheet && sheet.graphics) {
      for (var gi = 0; gi < sheet.graphics.length; gi++) {
        var graphic = sheet.graphics[gi]; if (!graphic.svgPath) continue;
        var gp; try { gp = new Path2D(graphic.svgPath); } catch (_) { continue; }
        var selectedGraphic = graphic.id === selectedGraphicId;
        ctx.save(); if (interaction.mode === 'graphicDrag' && selectedGraphic) ctx.translate(interaction.dxMm, -interaction.dyMm); ctx.strokeStyle = selectedGraphic ? c.accent : (graphic.layer === 'ENGRAVE' ? c.accentInk : c.ink);
        ctx.lineWidth = (selectedGraphic ? 2.2 : 1.35) / m.scale; ctx.lineJoin = 'round'; ctx.lineCap = 'round';
        ctx.stroke(gp);
        if (selectedGraphic) { ctx.setLineDash([5 / m.scale, 4 / m.scale]); ctx.lineWidth = 1 / m.scale; ctx.strokeRect(graphic.minX, sh-graphic.maxY, graphic.maxX-graphic.minX, graphic.maxY-graphic.minY); }
        ctx.restore();
      }
    }
    if (interaction.mode === 'drawGraphic') {
      var da=interaction.startWorld || screenToWorld(interaction.startX,interaction.startY,m);
      var db=interaction.curWorld || screenToWorld(interaction.curX,interaction.curY,m);
      ctx.save(); ctx.strokeStyle=drawLayer==='ENGRAVE'?c.accentInk:c.accent; ctx.lineWidth=1.8/m.scale; ctx.setLineDash([5/m.scale,3/m.scale]); ctx.beginPath();
      if(drawTool==='line'){ctx.moveTo(da.x,sh-da.y);ctx.lineTo(db.x,sh-db.y);}
      else if(drawTool==='circle'){ctx.arc(da.x,sh-da.y,Math.hypot(db.x-da.x,db.y-da.y),0,Math.PI*2);}
      else {ctx.rect(Math.min(da.x,db.x),sh-Math.max(da.y,db.y),Math.abs(db.x-da.x),Math.abs(db.y-da.y));}
      ctx.stroke();ctx.restore();
    }
    if (drawTool === 'arc' && arcPoints.length > 0 && cadHover) {
      ctx.save();
      ctx.strokeStyle = drawLayer === 'ENGRAVE' ? c.accentInk : c.accent;
      ctx.lineWidth = 1.8 / m.scale;
      ctx.setLineDash([5 / m.scale, 3 / m.scale]);
      if (arcPoints.length === 1) {
        ctx.beginPath();
        ctx.moveTo(arcPoints[0].x, sh - arcPoints[0].y);
        ctx.lineTo(cadHover.wx, sh - cadHover.wy);
        ctx.stroke();
      } else if (arcPoints.length === 2) {
        var arcDef = computeArcFrom3Points(arcPoints[0], arcPoints[1], { x: cadHover.wx, y: cadHover.wy });
        if (arcDef) {
          ctx.beginPath();
          var aStart = -arcDef.startDeg * Math.PI / 180;
          var aEnd = -(arcDef.startDeg + arcDef.sweepDeg) * Math.PI / 180;
          ctx.arc(arcDef.cx, sh - arcDef.cy, arcDef.r, aStart, aEnd, arcDef.sweepDeg > 0);
          ctx.stroke();
        } else {
          ctx.beginPath();
          ctx.moveTo(arcPoints[0].x, sh - arcPoints[0].y);
          ctx.lineTo(arcPoints[1].x, sh - arcPoints[1].y);
          ctx.stroke();
        }
      }
      ctx.restore();
    }
    if (cadHover && cadHover.preview) {
      var pv = cadHover.preview;
      ctx.save();
      if (pv.kind === 'trim' && pv.cut) {
        ctx.strokeStyle = c.err;
        ctx.lineWidth = 3.0 / m.scale;
        ctx.setLineDash([6 / m.scale, 4 / m.scale]);
        strokeEdgeItem(ctx, pv.cut, sh);
      } else if (pv.kind === 'extend' && pv.seg) {
        ctx.strokeStyle = c.ok;
        ctx.lineWidth = 2.6 / m.scale;
        ctx.setLineDash([5 / m.scale, 3 / m.scale]);
        strokeEdgeItem(ctx, pv.seg, sh);
        if (pv.hitX !== undefined) {
          ctx.setLineDash([]);
          ctx.beginPath();
          ctx.arc(pv.hitX, sh - pv.hitY, 4.5 / m.scale, 0, Math.PI * 2);
          ctx.stroke();
        }
      }
      ctx.restore();
    }
    if (partDrag && partDrag.active && partDrag.overCanvas && partDrag.pathCut) {
      var pObj = partDrag.part;
      var ox = partDrag.wx - pObj.width * 0.5;
      var oy = partDrag.wy - pObj.height * 0.5;
      ctx.save();
      ctx.translate(ox, sh - oy);
      ctx.fillStyle = c.accentSoft;
      ctx.globalAlpha = 0.45;
      try { ctx.fill(partDrag.pathCut, 'evenodd'); } catch (_) { }
      ctx.globalAlpha = 0.95;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.8 / m.scale;
      ctx.stroke(partDrag.pathCut);
      if (partDrag.pathEng) {
        ctx.strokeStyle = c.accentInk;
        ctx.lineWidth = 1.1 / m.scale;
        ctx.stroke(partDrag.pathEng);
      }
      ctx.restore();
    }
    ctx.restore();

    // Highlight the edge-alignment axis while the selected part is being dragged.
    if (edgeSnapGuide) {
      var es1 = worldToScreen(edgeSnapGuide.x1, edgeSnapGuide.y1, m);
      var es2 = worldToScreen(edgeSnapGuide.x2, edgeSnapGuide.y2, m);
      ctx.save();
      ctx.strokeStyle = c.ok;
      ctx.lineWidth = 2.5;
      ctx.setLineDash([7, 3]);
      ctx.beginPath();
      ctx.moveTo(es1.x, es1.y);
      ctx.lineTo(es2.x, es2.y);
      ctx.stroke();
      ctx.restore();
    }

    // Active Object Snap marker (drawn in crisp screen pixels)
    if (activeSnap && state && state.layout.hasLayout) {
      var sp = worldToScreen(activeSnap.x, activeSnap.y, m);
      ctx.save();
      ctx.strokeStyle = c.ok;
      ctx.fillStyle = c.surface;
      ctx.lineWidth = 1.8;
      var sr = 5.5;
      if (activeSnap.kind === 'endpoint') {
        ctx.fillRect(sp.x - sr, sp.y - sr, sr * 2, sr * 2);
        ctx.strokeRect(sp.x - sr, sp.y - sr, sr * 2, sr * 2);
      } else if (activeSnap.kind === 'midpoint') {
        ctx.beginPath();
        ctx.moveTo(sp.x, sp.y - sr - 1);
        ctx.lineTo(sp.x + sr + 1, sp.y + sr);
        ctx.lineTo(sp.x - sr - 1, sp.y + sr);
        ctx.closePath();
        ctx.fill();
        ctx.stroke();
      } else if (activeSnap.kind === 'edge') {
        ctx.beginPath();
        ctx.moveTo(sp.x - sr, sp.y - 2.5); ctx.lineTo(sp.x + sr, sp.y - 2.5);
        ctx.moveTo(sp.x - sr, sp.y + 2.5); ctx.lineTo(sp.x + sr, sp.y + 2.5);
        ctx.stroke();
      } else if (activeSnap.kind === 'center') {
        ctx.beginPath();
        ctx.arc(sp.x, sp.y, sr, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();
        ctx.beginPath();
        ctx.moveTo(sp.x - sr - 3, sp.y); ctx.lineTo(sp.x + sr + 3, sp.y);
        ctx.moveTo(sp.x, sp.y - sr - 3); ctx.lineTo(sp.x, sp.y + sr + 3);
        ctx.stroke();
      } else if (activeSnap.kind === 'nearest') {
        ctx.beginPath();
        ctx.moveTo(sp.x, sp.y - sr);
        ctx.lineTo(sp.x + sr, sp.y);
        ctx.lineTo(sp.x, sp.y + sr);
        ctx.lineTo(sp.x - sr, sp.y);
        ctx.closePath();
        ctx.fill();
        ctx.stroke();
      } else {
        ctx.beginPath();
        ctx.moveTo(sp.x - sr, sp.y - sr); ctx.lineTo(sp.x + sr, sp.y + sr);
        ctx.moveTo(sp.x + sr, sp.y - sr); ctx.lineTo(sp.x - sr, sp.y + sr);
        ctx.stroke();
      }
      ctx.font = '600 10px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.fillStyle = c.ok;
      ctx.fillText(activeSnap.label, sp.x + 9, sp.y - 7);
      ctx.restore();
    }

    // Ruler: circle / arc diameter & center highlight
    var activeMeasureCircle = measureState.circle || (drawTool === 'measure' && (!measureState.p1 || measureState.locked) ? measureState.hoverCircle : null);
    if (activeMeasureCircle && state && state.layout.hasLayout) {
      var mc = activeMeasureCircle;
      var mCenter = worldToScreen(mc.cx, mc.cy, m);
      var mRadPx = mc.r * m.scale;
      ctx.save();
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 2;
      ctx.setLineDash([6, 4]);
      ctx.beginPath();
      if (mc.isArc) {
        var ma1 = -mc.s * Math.PI / 180;
        var ma2 = -(mc.s + mc.sw) * Math.PI / 180;
        ctx.arc(mCenter.x, mCenter.y, mRadPx, ma1, ma2, mc.sw > 0);
      } else {
        ctx.arc(mCenter.x, mCenter.y, mRadPx, 0, Math.PI * 2);
      }
      ctx.stroke();
      // Diameter chord across center
      ctx.setLineDash([4, 3]);
      ctx.lineWidth = 1.5;
      ctx.beginPath();
      ctx.moveTo(mCenter.x - mRadPx, mCenter.y);
      ctx.lineTo(mCenter.x + mRadPx, mCenter.y);
      ctx.stroke();
      ctx.setLineDash([]);
      // Center crosshair mark
      ctx.fillStyle = c.surface;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.8;
      ctx.beginPath();
      ctx.arc(mCenter.x, mCenter.y, 4.5, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();
      ctx.beginPath();
      ctx.moveTo(mCenter.x - 8, mCenter.y); ctx.lineTo(mCenter.x + 8, mCenter.y);
      ctx.moveTo(mCenter.x, mCenter.y - 8); ctx.lineTo(mCenter.x, mCenter.y + 8);
      ctx.stroke();
      // Diameter readout pill
      var dLine1 = I18N.t('js.measCircleD', { d: fmtNum(mc.r * 2, 2) });
      var dLine2 = I18N.t('js.measCircleR', { r: fmtNum(mc.r, 2) });
      ctx.font = '600 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
      var dw1 = ctx.measureText(dLine1).width;
      ctx.font = '500 10.5px "Segoe UI Variable Text","Segoe UI",sans-serif';
      var dw2 = ctx.measureText(dLine2).width;
      var dpw = Math.max(dw1, dw2) + 18, dph = 36;
      var dbx = Math.max(8, Math.min(m.w - dpw - 8, mCenter.x - dpw * 0.5));
      var dby = Math.max(28, Math.min(m.h - dph - 8, mCenter.y - mRadPx - dph - 10));
      ctx.fillStyle = c.panel;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.25;
      roundRect(ctx, dbx, dby, dpw, dph, 7);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = c.ink;
      ctx.font = '600 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'top';
      ctx.fillText(dLine1, dbx + dpw * 0.5, dby + 4);
      ctx.fillStyle = c.ink2;
      ctx.font = '500 10.5px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.fillText(dLine2, dbx + dpw * 0.5, dby + 20);
      ctx.restore();
    }

    // Ruler / distance measurement overlay
    if (measureState.p1 && measureState.p2) {
      var mp1 = worldToScreen(measureState.p1.x, measureState.p1.y, m);
      var mp2 = worldToScreen(measureState.p2.x, measureState.p2.y, m);
      var mdx = measureState.p2.x - measureState.p1.x;
      var mdy = measureState.p2.y - measureState.p1.y;
      var mDist = Math.hypot(mdx, mdy);
      var mAng = Math.atan2(mdy, mdx) * 180 / Math.PI;
      ctx.save();
      // ΔX and ΔY dashed helper legs
      ctx.strokeStyle = c.ink3;
      ctx.lineWidth = 1;
      ctx.setLineDash([4, 4]);
      ctx.beginPath();
      ctx.moveTo(mp1.x, mp1.y);
      ctx.lineTo(mp2.x, mp1.y);
      ctx.lineTo(mp2.x, mp2.y);
      ctx.stroke();
      // Main noticeable dashed ruler segment with crisp halo
      ctx.setLineDash([]);
      ctx.strokeStyle = c.surface;
      ctx.lineWidth = 4.2;
      ctx.beginPath();
      ctx.moveTo(mp1.x, mp1.y);
      ctx.lineTo(mp2.x, mp2.y);
      ctx.stroke();
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 2.4;
      ctx.setLineDash([8, 5]);
      ctx.beginPath();
      ctx.moveTo(mp1.x, mp1.y);
      ctx.lineTo(mp2.x, mp2.y);
      ctx.stroke();
      ctx.setLineDash([]);
      // Endpoints
      [mp1, mp2].forEach(function (pt) {
        ctx.fillStyle = c.surface;
        ctx.strokeStyle = c.accent;
        ctx.lineWidth = 2;
        ctx.beginPath();
        ctx.arc(pt.x, pt.y, 4.5, 0, Math.PI * 2);
        ctx.fill();
        ctx.stroke();
      });
      // Readout pill directly on the line midpoint
      var line1 = I18N.t('js.measLine', { l: fmtNum(mDist, 2) });
      var line2 = 'ΔX ' + fmtNum(Math.abs(mdx), 1) + ' · ΔY ' + fmtNum(Math.abs(mdy), 1) + ' · ' + fmtNum(mAng, 1) + '°';
      ctx.font = '600 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
      var w1 = ctx.measureText(line1).width;
      ctx.font = '500 10.5px "Segoe UI Variable Text","Segoe UI",sans-serif';
      var w2 = ctx.measureText(line2).width;
      var pw = Math.max(w1, w2) + 18;
      var ph = 38;
      var bx = Math.max(8, Math.min(m.w - pw - 8, (mp1.x + mp2.x) * 0.5 - pw * 0.5));
      var by = Math.max(28, Math.min(m.h - ph - 8, (mp1.y + mp2.y) * 0.5 - ph * 0.5));
      ctx.fillStyle = c.panel;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 1.4;
      roundRect(ctx, bx, by, pw, ph, 7);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = c.ink;
      ctx.font = '600 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'top';
      ctx.fillText(line1, bx + pw * 0.5, by + 5);
      ctx.fillStyle = c.ink2;
      ctx.font = '500 10.5px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.fillText(line2, bx + pw * 0.5, by + 21);
      ctx.restore();
    }

    // Free rotate pivot + lever gizmo overlay
    if (freeRotate.active && drawTool === 'select' && state && state.layout && state.layout.selectedCount > 0 && !state.layout.reviewMode) {
      var fg = getFreeRotateHandleWorld(m);
      var gp = fg.pivotScr;
      var gh = fg.handleScr;
      ctx.save();
      if (interaction.mode === 'freeRotateArm' || Math.abs(freeRotate.deltaDeg) > 0.05) {
        var baseEnd = worldToScreen(
          freeRotate.pivotX + Math.cos(freeRotate.armAngleRad) * fg.armLenMm,
          freeRotate.pivotY + Math.sin(freeRotate.armAngleRad) * fg.armLenMm, m);
        ctx.strokeStyle = c.ink3;
        ctx.lineWidth = 1.4;
        ctx.setLineDash([4, 4]);
        ctx.beginPath();
        ctx.moveTo(gp.x, gp.y);
        ctx.lineTo(baseEnd.x, baseEnd.y);
        ctx.stroke();
        ctx.setLineDash([]);

        var startCanvasAng = -freeRotate.armAngleRad;
        var endCanvasAng = -(freeRotate.armAngleRad + freeRotate.deltaDeg * Math.PI / 180);
        var arcR = Math.min(40, Math.max(22, fg.armLenPx * 0.42));
        ctx.fillStyle = c.accentSoft;
        ctx.globalAlpha = 0.45;
        ctx.beginPath();
        ctx.moveTo(gp.x, gp.y);
        ctx.arc(gp.x, gp.y, arcR, startCanvasAng, endCanvasAng, freeRotate.deltaDeg > 0);
        ctx.closePath();
        ctx.fill();
        ctx.globalAlpha = 1;
        ctx.strokeStyle = c.accent;
        ctx.lineWidth = 1.6;
        ctx.beginPath();
        ctx.arc(gp.x, gp.y, arcR, startCanvasAng, endCanvasAng, freeRotate.deltaDeg > 0);
        ctx.stroke();
      }

      // Lever arm with crisp white halo
      ctx.strokeStyle = c.surface;
      ctx.lineWidth = 4.6;
      ctx.beginPath();
      ctx.moveTo(gp.x, gp.y);
      ctx.lineTo(gh.x, gh.y);
      ctx.stroke();
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 2.4;
      ctx.beginPath();
      ctx.moveTo(gp.x, gp.y);
      ctx.lineTo(gh.x, gh.y);
      ctx.stroke();

      // Pivot target
      var pHot = freeRotate.hoverPart === 'pivot' || interaction.mode === 'freeRotatePivot';
      ctx.fillStyle = pHot ? c.accent : c.surface;
      ctx.strokeStyle = c.accentInk;
      ctx.lineWidth = pHot ? 2.4 : 1.8;
      ctx.beginPath();
      ctx.arc(gp.x, gp.y, pHot ? 8.5 : 7, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();
      ctx.strokeStyle = pHot ? c.surface : c.accentInk;
      ctx.lineWidth = 1.4;
      ctx.beginPath();
      ctx.moveTo(gp.x - 11, gp.y); ctx.lineTo(gp.x + 11, gp.y);
      ctx.moveTo(gp.x, gp.y - 11); ctx.lineTo(gp.x, gp.y + 11);
      ctx.stroke();

      // Lever handle
      var hHot = freeRotate.hoverPart === 'handle' || interaction.mode === 'freeRotateArm';
      ctx.fillStyle = hHot ? c.accent : c.surface;
      ctx.strokeStyle = c.accent;
      ctx.lineWidth = 2.2;
      ctx.beginPath();
      ctx.arc(gh.x, gh.y, hHot ? 10.5 : 9, 0, Math.PI * 2);
      ctx.fill();
      ctx.stroke();
      ctx.fillStyle = hHot ? c.surface : c.accentInk;
      ctx.font = '700 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.textAlign = 'center';
      ctx.textBaseline = 'middle';
      ctx.fillText('↻', gh.x, gh.y + 0.5);

      if (interaction.mode === 'freeRotateArm' || freeRotate.hoverPart === 'handle') {
        var angLabel = (freeRotate.deltaDeg >= 0 ? '+' : '') + fmtNum(freeRotate.deltaDeg, 1) + '°' + (freeRotate.shiftSnap ? ' · 5°' : '');
        ctx.font = '600 12px "Segoe UI Variable Text","Segoe UI",sans-serif';
        var aw = ctx.measureText(angLabel).width + 16;
        var ax = Math.max(8, Math.min(m.w - aw - 8, gh.x + 14));
        var ay = Math.max(28, Math.min(m.h - 32, gh.y - 14));
        ctx.fillStyle = c.panel;
        ctx.strokeStyle = c.accent;
        ctx.lineWidth = 1.3;
        roundRect(ctx, ax, ay, aw, 24, 6);
        ctx.fill();
        ctx.stroke();
        ctx.fillStyle = c.ink;
        ctx.textAlign = 'center';
        ctx.textBaseline = 'middle';
        ctx.fillText(angLabel, ax + aw * 0.5, ay + 12.5);
      }
      ctx.restore();
    }

    // Box selection overlay
    if (interaction.mode === 'box' || interaction.mode === 'contourBox') {
      var x1 = Math.min(interaction.startX, interaction.curX);
      var y1 = Math.min(interaction.startY, interaction.curY);
      var bw = Math.abs(interaction.curX - interaction.startX);
      var bh = Math.abs(interaction.curY - interaction.startY);
      var isWindow = interaction.curX >= interaction.startX;
      ctx.save();
      ctx.fillStyle = isWindow ? c.selSoft : c.okSoft;
      ctx.globalAlpha = 0.35;
      ctx.fillRect(x1, y1, bw, bh);
      ctx.globalAlpha = 1;
      ctx.strokeStyle = isWindow ? c.sel : c.ok;
      ctx.lineWidth = 1.5;
      if (!isWindow) ctx.setLineDash([6, 4]);
      ctx.strokeRect(x1, y1, bw, bh);
      ctx.restore();
    }

    // Sheet top-left caption pill inside canvas
    if (sheet) {
      var cap = I18N.t('js.sheetCaption', {
        n: sheet.index + 1, total: state.sheets.length,
        w: sw, h: sh, gap: l.sheetGap, util: fmtNum(sheet.utilization, 1)
      });
      ctx.save();
      ctx.font = '500 11.5px "Segoe UI Variable Text","Segoe UI",sans-serif';
      ctx.fillStyle = sheet.valid ? c.ink2 : c.err;
      ctx.fillText(cap, 14, 20);
      ctx.restore();
    }
  }

  function roundRect(c2d, x, y, w, h, r) {
    c2d.beginPath();
    c2d.moveTo(x + r, y);
    c2d.arcTo(x + w, y, x + w, y + h, r);
    c2d.arcTo(x + w, y + h, x, y + h, r);
    c2d.arcTo(x, y + h, x, y, r);
    c2d.arcTo(x, y, x + w, y, r);
    c2d.closePath();
  }

  function hitTestLocal(sx, sy, m) {
    var sheet = activeSheetObj();
    if (!sheet || !sheet.placements || sheet.placements.length === 0) return -1;
    var world = screenToWorld(sx, sy, m);
    var tolMm = Math.max(0.5, 5 / m.scale);

    ctx.save();
    ctx.setTransform(1, 0, 0, 1, 0, 0);
    ctx.lineWidth = tolMm * 2;
    for (var i = sheet.placements.length - 1; i >= 0; i--) {
      var pl = sheet.placements[i];
      if (world.x < pl.minX - tolMm || world.x > pl.maxX + tolMm ||
          world.y < pl.minY - tolMm || world.y > pl.maxY + tolMm) continue;
      var v = variantCache.get(pl.variant);
      if (!v || !v.cutPath) { ctx.restore(); return i; }
      var lx = world.x - pl.x;
      var ly = -(world.y - pl.y);
      if ((v.cutFillPath && ctx.isPointInPath(v.cutFillPath, lx, ly, 'evenodd')) || ctx.isPointInStroke(v.cutPath, lx, ly)) {
        ctx.restore();
        return i;
      }
    }
    ctx.restore();
    return -1;
  }

  // ── 2D CAD Snap & Hover Preview Helpers ─────────────────────────
  function normDeg(deg) { return ((deg % 360) + 360) % 360; }

  function arcParamForAngle(startDeg, sweepDeg, angleDeg) {
    if (Math.abs(sweepDeg) < 1e-7) return 0;
    var delta = sweepDeg >= 0 ? normDeg(angleDeg - startDeg) : -normDeg(startDeg - angleDeg);
    var u = delta / sweepDeg;
    if (u > 1 && Math.abs(delta - sweepDeg) > 180)
      u = (delta - (sweepDeg >= 0 ? 360 : -360)) / sweepDeg;
    return u;
  }

  function edgeBounds(e) {
    if (e.k === 'L') return { minX: Math.min(e.x1, e.x2), minY: Math.min(e.y1, e.y2), maxX: Math.max(e.x1, e.x2), maxY: Math.max(e.y1, e.y2) };
    return { minX: e.x1 - e.r, minY: e.y1 - e.r, maxX: e.x1 + e.r, maxY: e.y1 + e.r };
  }

  function strokeEdgeItem(c2d, e, sh) {
    c2d.beginPath();
    if (e.k === 'L') {
      c2d.moveTo(e.x1, sh - e.y1);
      c2d.lineTo(e.x2, sh - e.y2);
    } else if (e.k === 'C') {
      c2d.arc(e.x1, sh - e.y1, e.r, 0, Math.PI * 2);
    } else if (e.k === 'A') {
      var a1 = -e.s * Math.PI / 180;
      var a2 = -(e.s + e.sw) * Math.PI / 180;
      c2d.arc(e.x1, sh - e.y1, e.r, a1, a2, e.sw > 0);
    }
    c2d.stroke();
  }

  function computeArcFrom3Points(p1, p2, p3) {
    var d = 2 * (p1.x * (p2.y - p3.y) + p2.x * (p3.y - p1.y) + p3.x * (p1.y - p2.y));
    if (Math.abs(d) < 1e-4) return null;
    var p1s = p1.x * p1.x + p1.y * p1.y;
    var p2s = p2.x * p2.x + p2.y * p2.y;
    var p3s = p3.x * p3.x + p3.y * p3.y;
    var cx = (p1s * (p2.y - p3.y) + p2s * (p3.y - p1.y) + p3s * (p1.y - p2.y)) / d;
    var cy = (p1s * (p3.x - p2.x) + p2s * (p1.x - p3.x) + p3s * (p2.x - p1.x)) / d;
    var r = Math.hypot(p1.x - cx, p1.y - cy);
    if (!isFinite(r) || r < 0.5 || r > 50000) return null;

    var a1 = normDeg(Math.atan2(p1.y - cy, p1.x - cx) * 180 / Math.PI);
    var a2 = normDeg(Math.atan2(p2.y - cy, p2.x - cx) * 180 / Math.PI);
    var a3 = normDeg(Math.atan2(p3.y - cy, p3.x - cx) * 180 / Math.PI);
    var ccw12 = normDeg(a2 - a1);
    var ccw13 = normDeg(a3 - a1);
    var sweep = ccw13 <= ccw12 ? ccw12 : ccw12 - 360;
    if (Math.abs(sweep) < 0.5) return null;
    return { cx: cx, cy: cy, r: r, startDeg: a1, sweepDeg: sweep };
  }

  function intersectLinesJS(x1, y1, x2, y2, x3, y3, x4, y4) {
    var rx = x2 - x1, ry = y2 - y1, sx = x4 - x3, sy = y4 - y3;
    var den = rx * sy - ry * sx;
    if (Math.abs(den) < 1e-10) return null;
    var dx = x3 - x1, dy = y3 - y1;
    return { t: (dx * sy - dy * sx) / den, u: (dx * ry - dy * rx) / den };
  }

  function intersectLineCircleJS(x1, y1, x2, y2, cx, cy, r) {
    var dx = x2 - x1, dy = y2 - y1, a = dx * dx + dy * dy;
    if (a <= 1e-12 || r <= 1e-6) return [];
    var fx = x1 - cx, fy = y1 - cy, b = 2 * (fx * dx + fy * dy), c = fx * fx + fy * fy - r * r;
    var disc = b * b - 4 * a * c;
    if (disc < -1e-6) return [];
    if (disc < 0) disc = 0;
    var sq = Math.sqrt(disc);
    var out = [{ x: x1 + ((-b - sq) / (2 * a)) * dx, y: y1 + ((-b - sq) / (2 * a)) * dy }];
    if (sq > 1e-7) out.push({ x: x1 + ((-b + sq) / (2 * a)) * dx, y: y1 + ((-b + sq) / (2 * a)) * dy });
    return out;
  }

  function intersectCirclesJS(x0, y0, r0, x1, y1, r1) {
    var dx = x1 - x0, dy = y1 - y0, d = Math.hypot(dx, dy);
    if (d <= 1e-7 || d > r0 + r1 + 1e-5 || d < Math.abs(r0 - r1) - 1e-5) return [];
    var a = (r0 * r0 - r1 * r1 + d * d) / (2 * d);
    var h2 = r0 * r0 - a * a;
    if (h2 < -1e-6) return [];
    var h = h2 > 0 ? Math.sqrt(h2) : 0;
    var xm = x0 + a * dx / d, ym = y0 + a * dy / d, rx = -dy * (h / d), ry = dx * (h / d);
    var pts = [{ x: xm + rx, y: ym + ry }];
    if (h > 1e-6) pts.push({ x: xm - rx, y: ym - ry });
    return pts;
  }

  function pointOnCircleOrArcJS(px, py, e) {
    if (e.k === 'C') return true;
    var ang = normDeg(Math.atan2(py - e.y1, px - e.x1) * 180 / Math.PI);
    var u = arcParamForAngle(e.s, e.sw, ang);
    return u >= -1e-3 && u <= 1 + 1e-3;
  }

  function intersectEdgePairJS(a, b) {
    var pts = [];
    if (a.k === 'L' && b.k === 'L') {
      var res = intersectLinesJS(a.x1, a.y1, a.x2, a.y2, b.x1, b.y1, b.x2, b.y2);
      if (res && res.t >= -1e-5 && res.t <= 1 + 1e-5 && res.u >= -1e-5 && res.u <= 1 + 1e-5)
        pts.push({ x: a.x1 + (a.x2 - a.x1) * res.t, y: a.y1 + (a.y2 - a.y1) * res.t });
    } else if (a.k === 'L' && b.k !== 'L') {
      var lc = intersectLineCircleJS(a.x1, a.y1, a.x2, a.y2, b.x1, b.y1, b.r);
      var dx = a.x2 - a.x1, dy = a.y2 - a.y1, len2 = dx * dx + dy * dy;
      for (var i = 0; i < lc.length; i++) {
        var t = len2 > 1e-12 ? ((lc[i].x - a.x1) * dx + (lc[i].y - a.y1) * dy) / len2 : 0;
        if (t >= -1e-5 && t <= 1 + 1e-5 && pointOnCircleOrArcJS(lc[i].x, lc[i].y, b)) pts.push(lc[i]);
      }
    } else if (a.k !== 'L' && b.k === 'L') {
      var lc2 = intersectLineCircleJS(b.x1, b.y1, b.x2, b.y2, a.x1, a.y1, a.r);
      var dx2 = b.x2 - b.x1, dy2 = b.y2 - b.y1, len2b = dx2 * dx2 + dy2 * dy2;
      for (var j = 0; j < lc2.length; j++) {
        var tb = len2b > 1e-12 ? ((lc2[j].x - b.x1) * dx2 + (lc2[j].y - b.y1) * dy2) / len2b : 0;
        if (tb >= -1e-5 && tb <= 1 + 1e-5 && pointOnCircleOrArcJS(lc2[j].x, lc2[j].y, a)) pts.push(lc2[j]);
      }
    } else {
      var cc = intersectCirclesJS(a.x1, a.y1, a.r, b.x1, b.y1, b.r);
      for (var k = 0; k < cc.length; k++) {
        if (pointOnCircleOrArcJS(cc[k].x, cc[k].y, a) && pointOnCircleOrArcJS(cc[k].x, cc[k].y, b)) pts.push(cc[k]);
      }
    }
    return pts;
  }

  function findBestSnap(wx, wy, m) {
    if (!snapState.master || !state || !state.activeEdges || state.activeEdges.length === 0) return null;
    var tol = Math.max(2.5, 11 / m.scale);
    var best = null, bestD = tol;
    function consider(x, y, kind, label) {
      var d = Math.hypot(x - wx, y - wy);
      if (d <= bestD) { bestD = d; best = { x: x, y: y, kind: kind, label: label }; }
    }

    var edges = state.activeEdges;
    var nearEdges = [];
    for (var i = 0; i < edges.length; i++) {
      var e = edges[i];
      var eb = edgeBounds(e);
      if (wx < eb.minX - tol || wx > eb.maxX + tol || wy < eb.minY - tol || wy > eb.maxY + tol) continue;
      nearEdges.push(e);

      if (e.k === 'L') {
        if (snapState.endpoint) {
          consider(e.x1, e.y1, 'endpoint', I18N.t('js.snapEnd'));
          consider(e.x2, e.y2, 'endpoint', I18N.t('js.snapEnd'));
        }
        if (snapState.midpoint) {
          consider((e.x1 + e.x2) * 0.5, (e.y1 + e.y2) * 0.5, 'midpoint', I18N.t('js.snapMid'));
        }
      } else if (e.k === 'C') {
        if (snapState.center) consider(e.x1, e.y1, 'center', I18N.t('js.snapCenter'));
      } else if (e.k === 'A') {
        if (snapState.center) consider(e.x1, e.y1, 'center', I18N.t('js.snapCenter'));
        if (snapState.endpoint) {
          var sRad = e.s * Math.PI / 180, eRad = (e.s + e.sw) * Math.PI / 180;
          consider(e.x1 + e.r * Math.cos(sRad), e.y1 + e.r * Math.sin(sRad), 'endpoint', I18N.t('js.snapEnd'));
          consider(e.x1 + e.r * Math.cos(eRad), e.y1 + e.r * Math.sin(eRad), 'endpoint', I18N.t('js.snapEnd'));
        }
        if (snapState.midpoint) {
          var mRad = (e.s + e.sw * 0.5) * Math.PI / 180;
          consider(e.x1 + e.r * Math.cos(mRad), e.y1 + e.r * Math.sin(mRad), 'midpoint', I18N.t('js.snapMid'));
        }
      }
    }

    if (snapState.center) {
      var sh = activeSheetObj();
      if (sh && sh.graphics) {
        for (var gi = 0; gi < sh.graphics.length; gi++) {
          var g = sh.graphics[gi];
          if (g.kind === 'Rectangle') consider(g.x1 + g.x2 * 0.5, g.y1 + g.y2 * 0.5, 'center', I18N.t('js.snapCenter'));
        }
      }
    }

    if (snapState.intersection && nearEdges.length >= 2) {
      var maxPairs = Math.min(nearEdges.length, 24);
      for (var a = 0; a < maxPairs; a++) {
        for (var b = a + 1; b < maxPairs; b++) {
          var pts = intersectEdgePairJS(nearEdges[a], nearEdges[b]);
          for (var p = 0; p < pts.length; p++) consider(pts[p].x, pts[p].y, 'intersection', I18N.t('js.snapInter'));
        }
      }
    }
    return best;
  }

  function findBestEdgeSnap(rawDx, rawDy, m) {
    if (!snapState.master || !snapState.edge || !state || !state.options ||
        state.options.snapToEdges === false || !state.activeEdges || state.activeEdges.length === 0) return null;
    var sheet = activeSheetObj();
    if (!sheet || !sheet.placements || !interaction.selBounds) return null;

    var tolerance = Math.max(1.0, Math.min(20.0, 10 / Math.max(0.05, m.scale)));
    var cam = state.options.cam || {};
    var kerf = Math.max(0.05, Math.min(5.0, Number(cam.outerKerfMm) || 0.20));
    var coedgeGap = Math.round(2 * kerf * 10000) / 10000;
    var snapGap = Math.max(coedgeGap, Number(state.layout && state.layout.sheetGap) || 0);
    var selected = new Set();
    for (var pi = 0; pi < sheet.placements.length; pi++) {
      if (sheet.placements[pi] && sheet.placements[pi].selected) selected.add(pi);
    }
    if (selected.size === 0) return null;

    var movingEdges = [], fixedEdges = [];
    var edges = state.activeEdges;
    for (var ei = 0; ei < edges.length; ei++) {
      var e = edges[ei];
      if (!e || e.isG || !e.outer || e.k !== 'L' || String(e.layer || '').toUpperCase() !== 'CUT' || e.pi == null || e.pi < 0) continue;
      var dx = e.x2 - e.x1, dy = e.y2 - e.y1;
      var len = Math.hypot(dx, dy);
      if (len < 6) continue;
      if (selected.has(e.pi)) movingEdges.push({ edge: e, len: len, ux: dx / len, uy: dy / len });
      else fixedEdges.push({ edge: e, len: len, minX: Math.min(e.x1, e.x2), maxX: Math.max(e.x1, e.x2), minY: Math.min(e.y1, e.y2), maxY: Math.max(e.y1, e.y2) });
    }
    if (movingEdges.length === 0 || fixedEdges.length === 0) return null;

    var best = null;
    var bestScore = tolerance + 1e-6;
    for (var mi = 0; mi < movingEdges.length; mi++) {
      var moving = movingEdges[mi];
      var source = moving.edge;
      var sx1 = source.x1 + rawDx, sy1 = source.y1 + rawDy;
      var sx2 = source.x2 + rawDx, sy2 = source.y2 + rawDy;
      var smMinX = Math.min(sx1, sx2), smMaxX = Math.max(sx1, sx2);
      var smMinY = Math.min(sy1, sy2), smMaxY = Math.max(sy1, sy2);
      var sourcePlacement = sheet.placements[source.pi];
      var sourceCx = sourcePlacement ? (sourcePlacement.minX + sourcePlacement.maxX) * 0.5 + rawDx : (sx1 + sx2) * 0.5;
      var sourceCy = sourcePlacement ? (sourcePlacement.minY + sourcePlacement.maxY) * 0.5 + rawDy : (sy1 + sy2) * 0.5;

      for (var fi = 0; fi < fixedEdges.length; fi++) {
        var fixed = fixedEdges[fi];
        var target = fixed.edge;
        var reach = tolerance + snapGap + 0.5;
        if (fixed.maxX < smMinX - reach || fixed.minX > smMaxX + reach ||
            fixed.maxY < smMinY - reach || fixed.minY > smMaxY + reach) continue;

        var tx = (target.x2 - target.x1) / fixed.len;
        var ty = (target.y2 - target.y1) / fixed.len;
        // Common-edge cutting needs parallel straight contour segments, not point proximity.
        var cross = moving.ux * ty - moving.uy * tx;
        var angularDrift = Math.abs(cross) * Math.min(moving.len, fixed.len);
        if (angularDrift > 0.35) continue;

        var nx = -ty, ny = tx;
        var sourceMidX = (sx1 + sx2) * 0.5;
        var sourceMidY = (sy1 + sy2) * 0.5;
        var distanceN = (sourceMidX - target.x1) * nx + (sourceMidY - target.y1) * ny;
        var targetPlacement = sheet.placements[target.pi];
        var targetCx = targetPlacement ? (targetPlacement.minX + targetPlacement.maxX) * 0.5 : (target.x1 + target.x2) * 0.5;
        var targetCy = targetPlacement ? (targetPlacement.minY + targetPlacement.maxY) * 0.5 : (target.y1 + target.y2) * 0.5;
        var sideProbe = (sourceCx - targetCx) * nx + (sourceCy - targetCy) * ny;
        var side = Math.abs(sideProbe) > 0.01 ? Math.sign(sideProbe) : Math.sign(distanceN);
        if (!side) continue;

        // Keep the normal nesting clearance while aligning the geometric edges.
        // The explicit Coedge command later reduces this to 2 × Kerf and creates the shared cut.
        var normalCorrection = side * snapGap - distanceN;
        var targetLength = fixed.len;
        var q1 = (sx1 - target.x1) * tx + (sy1 - target.y1) * ty;
        var q2 = (sx2 - target.x1) * tx + (sy2 - target.y1) * ty;
        var sourceLo = Math.min(q1, q2), sourceHi = Math.max(q1, q2);
        var alongGap = Math.max(0, -sourceHi, sourceLo - targetLength);
        if (alongGap > tolerance) continue;
        // Preserve an already-maximal overlap. Move only enough to fully contain
        // the shorter edge inside the longer one; do not force their centres to match.
        var sourceLength = sourceHi - sourceLo;
        var minAlongCorrection = sourceLength >= targetLength
          ? targetLength - sourceHi
          : -sourceLo;
        var maxAlongCorrection = sourceLength >= targetLength
          ? -sourceLo
          : targetLength - sourceHi;
        var alongCorrection = Math.max(minAlongCorrection, Math.min(maxAlongCorrection, 0));
        if (Math.abs(alongCorrection) > tolerance) continue;

        var snapDistance = Math.hypot(normalCorrection, alongCorrection);
        if (snapDistance > tolerance || snapDistance >= bestScore) continue;
        var totalDx = alongCorrection * tx + normalCorrection * nx;
        var totalDy = alongCorrection * ty + normalCorrection * ny;
        var movedLo = sourceLo + alongCorrection;
        var movedHi = sourceHi + alongCorrection;
        var overlapLo = Math.max(0, movedLo), overlapHi = Math.min(targetLength, movedHi);
        if (overlapHi - overlapLo < Math.max(4, Math.min(moving.len, fixed.len) * 0.15)) continue;

        var halfGap = side * snapGap * 0.5;
        var guide = {
          x1: target.x1 + tx * overlapLo + nx * halfGap,
          y1: target.y1 + ty * overlapLo + ny * halfGap,
          x2: target.x1 + tx * overlapHi + nx * halfGap,
          y2: target.y1 + ty * overlapHi + ny * halfGap
        };
        bestScore = snapDistance;
        best = {
          dx: totalDx,
          dy: totalDy,
          guide: guide,
          x: (guide.x1 + guide.x2) * 0.5,
          y: (guide.y1 + guide.y2) * 0.5,
          label: I18N.t('js.snapEdge')
        };
      }
    }
    return best;
  }

  function snapPoint(wx, wy, m) {
    var sp = findBestSnap(wx, wy, m);
    activeSnap = sp;
    return sp ? { x: sp.x, y: sp.y, snapped: true } : { x: wx, y: wy, snapped: false };
  }

  function findMeasureSnap(wx, wy, m) {
    var tol = Math.max(2.5, 12 / m.scale);
    var edges = (state && state.activeEdges) ? state.activeEdges : [];
    var snap = findBestSnap(wx, wy, m);
    var hoverCircle = null;
    var bestCircleD = tol;
    var bestNear = null, bestNearD = tol;

    for (var i = 0; i < edges.length; i++) {
      var e = edges[i];
      var eb = edgeBounds(e);
      if (wx < eb.minX - tol || wx > eb.maxX + tol || wy < eb.minY - tol || wy > eb.maxY + tol) continue;

      if (e.k === 'C' || e.k === 'A') {
        var dCenter = Math.hypot(wx - e.x1, wy - e.y1);
        var dEdge = distanceToEdgeJS(e, wx, wy);
        if (dCenter <= tol && dCenter < dEdge && dCenter < e.r * 0.6 && dCenter < bestCircleD) {
          bestCircleD = dCenter;
          hoverCircle = { cx: e.x1, cy: e.y1, r: e.r, isArc: e.k === 'A', s: e.s, sw: e.sw, viaCenter: true };
          if (!snap || snap.kind === 'center') {
            snap = { x: e.x1, y: e.y1, kind: 'center', label: I18N.t('js.snapCenterDiam', { d: fmtNum(e.r * 2, 1) }) };
          }
        } else if (dEdge <= tol && dEdge < bestCircleD) {
          bestCircleD = dEdge;
          hoverCircle = { cx: e.x1, cy: e.y1, r: e.r, isArc: e.k === 'A', s: e.s, sw: e.sw, viaCenter: false };
          var ang = Math.atan2(wy - e.y1, wx - e.x1);
          if (dEdge < bestNearD) {
            bestNearD = dEdge;
            bestNear = { x: e.x1 + e.r * Math.cos(ang), y: e.y1 + e.r * Math.sin(ang), kind: 'nearest', label: I18N.t('js.snapDiamUnit', { d: fmtNum(e.r * 2, 1) }) };
          }
        }
      } else if (e.k === 'L') {
        var dx = e.x2 - e.x1, dy = e.y2 - e.y1, len2 = dx * dx + dy * dy;
        var t = len2 > 1e-12 ? Math.max(0, Math.min(1, ((wx - e.x1) * dx + (wy - e.y1) * dy) / len2)) : 0;
        var nx = e.x1 + t * dx, ny = e.y1 + t * dy;
        var dLine = Math.hypot(wx - nx, wy - ny);
        if (dLine < bestNearD) {
          bestNearD = dLine;
          bestNear = { x: nx, y: ny, kind: 'nearest', label: I18N.t('js.snapOnSeg') };
        }
      }
    }

    if (!snap && bestNear) snap = bestNear;
    return { snap: snap, hoverCircle: hoverCircle };
  }

  function distanceToEdgeJS(e, px, py) {
    if (e.k === 'L') {
      var dx = e.x2 - e.x1, dy = e.y2 - e.y1, d = dx * dx + dy * dy;
      var t = d > 1e-12 ? Math.max(0, Math.min(1, ((px - e.x1) * dx + (py - e.y1) * dy) / d)) : 0;
      return Math.hypot(px - (e.x1 + t * dx), py - (e.y1 + t * dy));
    }
    var dc = Math.hypot(px - e.x1, py - e.y1);
    if (e.k === 'C') return Math.abs(dc - e.r);
    var ang = normDeg(Math.atan2(py - e.y1, px - e.x1) * 180 / Math.PI);
    var u = arcParamForAngle(e.s, e.sw, ang);
    if (u >= 0 && u <= 1) return Math.abs(dc - e.r);
    var sRad = e.s * Math.PI / 180, eRad = (e.s + e.sw) * Math.PI / 180;
    return Math.min(
      Math.hypot(px - (e.x1 + e.r * Math.cos(sRad)), py - (e.y1 + e.r * Math.sin(sRad))),
      Math.hypot(px - (e.x1 + e.r * Math.cos(eRad)), py - (e.y1 + e.r * Math.sin(eRad)))
    );
  }

  function sameTarget(a, b) {
    return a.isG === b.isG && a.gid === b.gid && a.pi === b.pi && a.ei === b.ei && a.si === b.si;
  }

  function computeJsTrimOrExtendPreview(tool, wx, wy, tol) {
    if (!state || !state.activeEdges || state.activeEdges.length === 0) return null;
    var edges = state.activeEdges;
    var target = null, bestD = tol;
    for (var i = 0; i < edges.length; i++) {
      var d = distanceToEdgeJS(edges[i], wx, wy);
      if (d <= bestD) { bestD = d; target = edges[i]; }
    }
    if (!target) return null;

    if (tool === 'trim') {
      if (target.k === 'L') {
        var dx = target.x2 - target.x1, dy = target.y2 - target.y1, len2 = dx * dx + dy * dy;
        if (len2 <= 1e-8) return null;
        var tClick = Math.max(0, Math.min(1, ((wx - target.x1) * dx + (wy - target.y1) * dy) / len2));
        var cuts = [];
        for (var j = 0; j < edges.length; j++) {
          if (sameTarget(edges[j], target)) continue;
          var pts = intersectEdgePairJS(target, edges[j]);
          for (var p = 0; p < pts.length; p++) {
            var t = ((pts[p].x - target.x1) * dx + (pts[p].y - target.y1) * dy) / len2;
            if (t > 1e-5 && t < 1 - 1e-5) cuts.push(t);
          }
        }
        if (cuts.length === 0) return null;
        cuts.sort(function (a, b) { return a - b; });
        var stops = [0].concat(cuts).concat([1]);
        var segIdx = 0;
        for (var s = 0; s < stops.length - 1; s++) {
          if (tClick >= stops[s] - 1e-6 && tClick <= stops[s + 1] + 1e-6) { segIdx = s; break; }
        }
        var ta = stops[segIdx], tb = stops[segIdx + 1];
        return { kind: 'trim', target: target, cut: { k: 'L', x1: target.x1 + dx * ta, y1: target.y1 + dy * ta, x2: target.x1 + dx * tb, y2: target.y1 + dy * tb } };
      }
      if (target.k === 'C') {
        var angs = [];
        for (var jc = 0; jc < edges.length; jc++) {
          if (sameTarget(edges[jc], target)) continue;
          var ptsc = intersectEdgePairJS(target, edges[jc]);
          for (var pc = 0; pc < ptsc.length; pc++)
            angs.push(normDeg(Math.atan2(ptsc[pc].y - target.y1, ptsc[pc].x - target.x1) * 180 / Math.PI));
        }
        angs.sort(function (a, b) { return a - b; });
        var clean = [];
        for (var ca = 0; ca < angs.length; ca++) if (clean.length === 0 || Math.abs(angs[ca] - clean[clean.length - 1]) > 0.05) clean.push(angs[ca]);
        if (clean.length < 2) return null;
        var clickA = normDeg(Math.atan2(wy - target.y1, wx - target.x1) * 180 / Math.PI);
        var si = clean.length - 1;
        for (var ci = 0; ci < clean.length - 1; ci++) if (clickA >= clean[ci] && clickA <= clean[ci + 1]) { si = ci; break; }
        var a0 = clean[si], a1 = clean[(si + 1) % clean.length], sw = normDeg(a1 - a0) || 360;
        return { kind: 'trim', target: target, cut: { k: 'A', x1: target.x1, y1: target.y1, r: target.r, s: a0, sw: sw } };
      }
      if (target.k === 'A') {
        var clickAa = normDeg(Math.atan2(wy - target.y1, wx - target.x1) * 180 / Math.PI);
        var uClick = Math.max(0, Math.min(1, arcParamForAngle(target.s, target.sw, clickAa)));
        var uCuts = [];
        for (var ja = 0; ja < edges.length; ja++) {
          if (sameTarget(edges[ja], target)) continue;
          var ptsa = intersectEdgePairJS(target, edges[ja]);
          for (var pa = 0; pa < ptsa.length; pa++) {
            var ua = arcParamForAngle(target.s, target.sw, normDeg(Math.atan2(ptsa[pa].y - target.y1, ptsa[pa].x - target.x1) * 180 / Math.PI));
            if (ua > 1e-4 && ua < 1 - 1e-4) uCuts.push(ua);
          }
        }
        if (uCuts.length === 0) return null;
        uCuts.sort(function (a, b) { return a - b; });
        var uStops = [0].concat(uCuts).concat([1]), sIdx = 0;
        for (var us = 0; us < uStops.length - 1; us++) if (uClick >= uStops[us] - 1e-5 && uClick <= uStops[us + 1] + 1e-5) { sIdx = us; break; }
        var ua0 = uStops[sIdx], ua1 = uStops[sIdx + 1];
        return { kind: 'trim', target: target, cut: { k: 'A', x1: target.x1, y1: target.y1, r: target.r, s: normDeg(target.s + ua0 * target.sw), sw: (ua1 - ua0) * target.sw } };
      }
    }

    if (tool === 'extend' && target.k === 'L') {
      var edx = target.x2 - target.x1, edy = target.y2 - target.y1, elen = Math.hypot(edx, edy);
      if (elen <= 1e-6) return null;
      var extStart = Math.hypot(wx - target.x1, wy - target.y1) < Math.hypot(wx - target.x2, wy - target.y2);
      var ox = extStart ? target.x1 : target.x2, oy = extStart ? target.y1 : target.y2;
      var ux = (extStart ? -edx : edx) / elen, uy = (extStart ? -edy : edy) / elen;
      var bestExt = Infinity, hitX = 0, hitY = 0;
      for (var k = 0; k < edges.length; k++) {
        var b = edges[k];
        if (sameTarget(b, target)) continue;
        if (b.k === 'L') {
          var ir = intersectLinesJS(ox, oy, ox + ux, oy + uy, b.x1, b.y1, b.x2, b.y2);
          if (ir && ir.t > 1e-4 && ir.u >= -1e-5 && ir.u <= 1 + 1e-5 && ir.t < bestExt) {
            bestExt = ir.t; hitX = ox + ux * ir.t; hitY = oy + uy * ir.t;
          }
        } else {
          var ic = intersectLineCircleJS(ox, oy, ox + ux, oy + uy, b.x1, b.y1, b.r);
          for (var m = 0; m < ic.length; m++) {
            var dt = (ic[m].x - ox) * ux + (ic[m].y - oy) * uy;
            if (dt > 1e-4 && dt < bestExt && pointOnCircleOrArcJS(ic[m].x, ic[m].y, b)) {
              bestExt = dt; hitX = ic[m].x; hitY = ic[m].y;
            }
          }
        }
      }
      if (!isFinite(bestExt)) return null;
      return { kind: 'extend', target: target, hitX: hitX, hitY: hitY, seg: { k: 'L', x1: ox, y1: oy, x2: hitX, y2: hitY } };
    }
    if (tool === 'split') {
      var bestLine = null, bestLd = tol;
      for (var sl = 0; sl < edges.length; sl++) {
        var se = edges[sl];
        if (!se.isG || se.k !== 'L') continue;
        var sd = distanceToEdgeJS(se, wx, wy);
        if (sd <= bestLd) { bestLd = sd; bestLine = se; }
      }
      if (!bestLine) return null;
      return { kind: 'extend', target: bestLine, seg: { k: 'L', x1: bestLine.x1, y1: bestLine.y1, x2: bestLine.x2, y2: bestLine.y2 } };
    }
    return null;
  }

  // ── Canvas Mouse & Wheel Events ─────────────────────────────────
  function hitTestGraphicLocal(sx, sy, m) {
    var sheet = activeSheetObj();
    if (!sheet || !sheet.graphics) return null;
    var w = screenToWorld(sx, sy, m), tol = Math.max(1, 7 / m.scale);
    function segmentDistance(px, py, ax, ay, bx, by) {
      var dx=bx-ax, dy=by-ay, d=dx*dx+dy*dy;
      var t=d>1e-12?Math.max(0,Math.min(1,((px-ax)*dx+(py-ay)*dy)/d)):0;
      return Math.hypot(px-(ax+t*dx),py-(ay+t*dy));
    }
    for (var i = sheet.graphics.length - 1; i >= 0; i--) {
      var g = sheet.graphics[i], hit = false;
      if (g.kind === 'Line') {
        hit = segmentDistance(w.x,w.y,g.x1,g.y1,g.x2,g.y2) <= tol;
      } else if (g.kind === 'Circle') {
        hit = Math.abs(Math.hypot(w.x-g.x1,w.y-g.y1)-g.x2) <= tol;
      } else if (g.kind === 'Arc') {
        var ang = normDeg(Math.atan2(w.y - g.y1, w.x - g.x1) * 180 / Math.PI);
        var u = arcParamForAngle(g.y2, g.arcSweep || 0, ang);
        hit = u >= -0.05 && u <= 1.05 && Math.abs(Math.hypot(w.x - g.x1, w.y - g.y1) - g.x2) <= tol;
      } else if (g.kind === 'Rectangle') {
        var x0=g.x1,y0=g.y1,x1=g.x1+g.x2,y1=g.y1+g.y2,r=Math.max(0,Math.min(g.cornerRadius||0,g.x2*0.499,g.y2*0.499));
        if (r <= 0.01) {
          hit = (Math.abs(w.x-x0)<=tol||Math.abs(w.x-x1)<=tol) && w.y>=y0-tol && w.y<=y1+tol ||
                 (Math.abs(w.y-y0)<=tol||Math.abs(w.y-y1)<=tol) && w.x>=x0-tol && w.x<=x1+tol;
        } else {
          hit = (Math.abs(w.x-x0)<=tol && w.y>=y0+r && w.y<=y1-r) ||
                (Math.abs(w.x-x1)<=tol && w.y>=y0+r && w.y<=y1-r) ||
                (Math.abs(w.y-y0)<=tol && w.x>=x0+r && w.x<=x1-r) ||
                (Math.abs(w.y-y1)<=tol && w.x>=x0+r && w.x<=x1-r) ||
                Math.abs(Math.hypot(w.x-(x0+r),w.y-(y0+r))-r)<=tol && w.x<=x0+r && w.y<=y0+r ||
                Math.abs(Math.hypot(w.x-(x1-r),w.y-(y0+r))-r)<=tol && w.x>=x1-r && w.y<=y0+r ||
                Math.abs(Math.hypot(w.x-(x1-r),w.y-(y1-r))-r)<=tol && w.x>=x1-r && w.y>=y1-r ||
                Math.abs(Math.hypot(w.x-(x0+r),w.y-(y1-r))-r)<=tol && w.x<=x0+r && w.y>=y1-r;
        }
      } else {
        hit = w.x>=g.minX-tol && w.x<=g.maxX+tol && w.y>=g.minY-tol && w.y<=g.maxY+tol;
      }
      if (hit) return g;
    }
    return null;
  }

  canvas.addEventListener('mousedown', function (e) {
    hideMenus();
    if (!state || !state.layout.hasLayout) return;
    var rect = canvas.getBoundingClientRect();
    var sx = e.clientX - rect.left;
    var sy = e.clientY - rect.top;
    var m = getCanvasMetrics();

    if (e.button === 1 || (e.button === 0 && view.spaceDown)) {
      interaction.mode = 'pan';
      interaction.startX = e.clientX;
      interaction.startY = e.clientY;
      canvas.style.cursor = 'grabbing';
      e.preventDefault();
      return;
    }

    if (e.button === 2) {
      if (drawTool === 'measure' && (measureState.p1 || measureState.circle)) { measureState = { p1: null, p2: null, locked: false, circle: null, hoverCircle: null }; drawCanvas(); return; }
      if (drawTool === 'arc' && arcPoints.length > 0) { arcPoints = []; drawCanvas(); return; }
      if (drawTool === 'contour') {
        var worldR = screenToWorld(sx, sy, m);
        var tolR = Math.max(2.0, 10 / m.scale);
        var cHit = hitTestContour(worldR.x, worldR.y, tolR);
        if (cHit && !selectedContours.has(cHit.key)) {
          selectedContours.clear();
          selectedContours.set(cHit.key, { pi: cHit.pi, ci: cHit.ci });
          renderContourBar();
          drawCanvas();
        }
        openContourContextMenu(e.clientX, e.clientY);
        return;
      }
      var rHit = hitTestLocal(sx, sy, m);
      if (rHit >= 0) {
        var sh = activeSheetObj();
        if (sh && !sh.placements[rHit].selected) {
          act('selectIndices', { indices: [rHit], activeIndex: rHit });
        }
      }
      openCanvasContextMenu(e.clientX, e.clientY, rHit);
      return;
    }

    if (e.button !== 0) return;
    var additive = e.ctrlKey || e.shiftKey;
    if (drawTool === 'contour') {
      var rawC = screenToWorld(sx, sy, m);
      var tolC = Math.max(2.0, 10 / m.scale);
      var hitC = hitTestContour(rawC.x, rawC.y, tolC);
      if (hitC) {
        if (e.ctrlKey) {
          if (selectedContours.has(hitC.key)) selectedContours.delete(hitC.key);
          else selectedContours.set(hitC.key, { pi: hitC.pi, ci: hitC.ci });
        } else if (e.shiftKey) {
          selectedContours.set(hitC.key, { pi: hitC.pi, ci: hitC.ci });
        } else {
          selectedContours.clear();
          selectedContours.set(hitC.key, { pi: hitC.pi, ci: hitC.ci });
        }
        renderContourBar();
        drawCanvas();
        return;
      }
      interaction.mode = 'contourBox';
      interaction.startX = sx;
      interaction.startY = sy;
      interaction.curX = sx;
      interaction.curY = sy;
      interaction.additive = additive;
      drawCanvas();
      return;
    }
    if (drawTool === 'microjoint') {
      var rawMj = screenToWorld(sx, sy, m);
      var tolMj = Math.max(2.5, 10 / m.scale);
      act('toggleMicrojointAt', { wx: rawMj.x, wy: rawMj.y, tol: tolMj });
      return;
    }
    if (drawTool === 'measure') {
      var rawM = screenToWorld(sx, sy, m);
      var ms = findMeasureSnap(rawM.x, rawM.y, m);
      activeSnap = ms.snap;
      if ((!measureState.p1 || measureState.locked) && ms.hoverCircle && !ms.hoverCircle.viaCenter) {
        measureState = { p1: null, p2: null, locked: true, circle: ms.hoverCircle, hoverCircle: ms.hoverCircle };
        setStatus(I18N.t('js.measStatusCircle', {
          d: fmtNum(ms.hoverCircle.r * 2, 2), r: fmtNum(ms.hoverCircle.r, 2),
          x: fmtNum(ms.hoverCircle.cx, 1), y: fmtNum(ms.hoverCircle.cy, 1)
        }));
        drawCanvas();
        return;
      }
      var snM = ms.snap ? { x: ms.snap.x, y: ms.snap.y } : { x: rawM.x, y: rawM.y };
      if (!measureState.p1 || measureState.locked) {
        measureState = { p1: { x: snM.x, y: snM.y }, p2: { x: snM.x, y: snM.y }, locked: false, circle: null, hoverCircle: ms.hoverCircle };
        setStatus(I18N.t('js.measStatusFirstPt'));
      } else {
        var mp2 = { x: snM.x, y: snM.y };
        if (e.shiftKey) {
          var ma = Math.atan2(mp2.y - measureState.p1.y, mp2.x - measureState.p1.x);
          var mSn = Math.round(ma / (Math.PI / 4)) * (Math.PI / 4);
          var mLn = Math.hypot(mp2.x - measureState.p1.x, mp2.y - measureState.p1.y);
          mp2 = { x: measureState.p1.x + Math.cos(mSn) * mLn, y: measureState.p1.y + Math.sin(mSn) * mLn };
        }
        measureState.p2 = mp2;
        measureState.locked = true;
        var mdx1 = mp2.x - measureState.p1.x, mdy1 = mp2.y - measureState.p1.y;
        setStatus(I18N.t('js.measStatusDist', {
          l: fmtNum(Math.hypot(mdx1, mdy1), 2),
          dx: fmtNum(Math.abs(mdx1), 1), dy: fmtNum(Math.abs(mdy1), 1),
          ang: fmtNum(Math.atan2(mdy1, mdx1) * 180 / Math.PI, 1)
        }));
      }
      drawCanvas();
      return;
    }
    if (drawTool === 'text') {
      var rawT = screenToWorld(sx, sy, m);
      var snT = snapPoint(rawT.x, rawT.y, m);
      pendingTextPoint = { x: snT.x, y: snT.y };
      $('textPromptBackdrop').hidden = false;
      setDrawTool('select');
      return;
    }
    if (drawTool === 'trim' || drawTool === 'extend' || drawTool === 'split') {
      var rawCad = screenToWorld(sx, sy, m);
      var tolCad = Math.max(2, 10 / m.scale);
      var pv = computeJsTrimOrExtendPreview(drawTool, rawCad.x, rawCad.y, tolCad);
      if (drawTool === 'split')
        act('splitAt', { wx: rawCad.x, wy: rawCad.y, tol: tolCad, graphicId: pv && pv.target ? pv.target.gid : '' });
      else
        act(drawTool === 'trim' ? 'trimAt' : 'extendAt', { wx: rawCad.x, wy: rawCad.y, tol: tolCad, target: pv ? pv.target : null });
      return;
    }
    if (drawTool === 'arc') {
      var rawA = screenToWorld(sx, sy, m);
      var snA = snapPoint(rawA.x, rawA.y, m);
      arcPoints.push({ x: snA.x, y: snA.y });
      if (arcPoints.length >= 3) {
        var arcDef = computeArcFrom3Points(arcPoints[0], arcPoints[1], arcPoints[2]);
        arcPoints = [];
        if (arcDef) {
          act('addGraphic', {
            kind: 'Arc',
            layer: drawLayer,
            x1: arcDef.cx,
            y1: arcDef.cy,
            x2: arcDef.r,
            y2: arcDef.startDeg,
            arcSweep: arcDef.sweepDeg
          });
        } else {
          setStatus(I18N.t('js.arcCollinear'));
        }
      }
      drawCanvas();
      return;
    }
    if (drawTool !== 'select') {
      var wpRaw = screenToWorld(sx, sy, m);
      var wp = snapPoint(wpRaw.x, wpRaw.y, m);
      interaction.mode = 'drawGraphic';
      interaction.startX = sx; interaction.startY = sy;
      interaction.curX = sx; interaction.curY = sy;
      interaction.startWorld = { x: wp.x, y: wp.y };
      interaction.curWorld = { x: wp.x, y: wp.y };
      drawCanvas();
      return;
    }
    if (freeRotate.active && !state.layout.reviewMode && state.layout.selectedCount > 0) {
      var fgDown = getFreeRotateHandleWorld(m);
      var distHandle = Math.hypot(sx - fgDown.handleScr.x, sy - fgDown.handleScr.y);
      var distPivot = Math.hypot(sx - fgDown.pivotScr.x, sy - fgDown.pivotScr.y);
      var distArm = distToSegmentSq(sx, sy, fgDown.pivotScr.x, fgDown.pivotScr.y, fgDown.handleScr.x, fgDown.handleScr.y);
      if (distHandle <= 15 || (distPivot > 16 && distArm <= 64)) {
        var wArm = screenToWorld(sx, sy, m);
        interaction.mode = 'freeRotateArm';
        freeRotate.startMouseAngleRad = Math.atan2(wArm.y - freeRotate.pivotY, wArm.x - freeRotate.pivotX);
        freeRotate.startArmAngleRad = freeRotate.armAngleRad;
        freeRotate.deltaDeg = 0;
        freeRotate.shiftSnap = !!e.shiftKey;
        canvas.style.cursor = 'grabbing';
        drawCanvas();
        return;
      }
      if (distPivot <= 15) {
        interaction.mode = 'freeRotatePivot';
        canvas.style.cursor = 'move';
        drawCanvas();
        return;
      }
      var wPiv = screenToWorld(sx, sy, m);
      var snPiv = snapPoint(wPiv.x, wPiv.y, m);
      freeRotate.pivotX = snPiv.x;
      freeRotate.pivotY = snPiv.y;
      activeSnap = snPiv.snapped ? snPiv : null;
      interaction.mode = 'freeRotatePivot';
      canvas.style.cursor = 'move';
      drawCanvas();
      return;
    }
    var hit = hitTestLocal(sx, sy, m);
    var graphicHit = hitTestGraphicLocal(sx, sy, m);
    if (graphicHit && (hit < 0 || graphicHit.id === selectedGraphicId)) {
      if (state.layout.reviewMode) { setStatus(I18N.t('js.reviewLocked')); return; }
      selectedGraphicId=graphicHit.id; interaction.mode='graphicDrag'; interaction.graphicId=graphicHit.id; interaction.startX=sx; interaction.startY=sy; interaction.dxMm=0; interaction.dyMm=0; canvas.style.cursor='move'; drawCanvas(); return;
    }

    if (hit >= 0) {
      // A placement selection must take precedence over a previously selected sheet graphic.
      selectedGraphicId = null; selectedGraphicSheetIndex = -1;
      if (additive) {
        var world = screenToWorld(sx, sy, m);
        act('canvasClick', { wx: world.x, wy: world.y, tol: Math.max(0.1, 5 / m.scale), additive: true });
        return;
      }
      var sheet = activeSheetObj();
      if (sheet && !sheet.placements[hit].selected) {
        var hitGid = sheet.placements[hit].groupId || '';
        var selList = [];
        for (var k = 0; k < sheet.placements.length; k++) {
          var onG = (k === hit) || (hitGid && sheet.placements[k].groupId === hitGid);
          sheet.placements[k].selected = onG;
          if (onG) selList.push(k);
        }
        act('selectIndices', { indices: selList, activeIndex: hit });
      }
      if (state.layout.reviewMode) {
        setStatus(I18N.t('js.reviewPending'));
        return;
      }
      interaction.mode = 'drag';
      interaction.startX = sx;
      interaction.startY = sy;
      interaction.curX = sx;
      interaction.curY = sy;
      interaction.dxMm = 0;
      interaction.dyMm = 0;
      interaction.dragValid = true;
      var sMinX = Infinity, sMinY = Infinity, sMaxX = -Infinity, sMaxY = -Infinity;
      if (sheet && sheet.placements) {
        for (var si = 0; si < sheet.placements.length; si++) {
          var spl = sheet.placements[si];
          if (!spl.selected) continue;
          sMinX = Math.min(sMinX, spl.minX);
          sMinY = Math.min(sMinY, spl.minY);
          sMaxX = Math.max(sMaxX, spl.maxX);
          sMaxY = Math.max(sMaxY, spl.maxY);
        }
      }
      interaction.selBounds = isFinite(sMinX) ? { minX: sMinX, minY: sMinY, maxX: sMaxX, maxY: sMaxY } : null;
      gridSnapGuide = null;
      edgeSnapGuide = null;
      activeSnap = null;
      canvas.style.cursor = 'move';
      drawCanvas();
    } else {
      selectedGraphicId=null; selectedGraphicSheetIndex=-1;
      interaction.mode = 'box';
      interaction.startX = sx;
      interaction.startY = sy;
      interaction.curX = sx;
      interaction.curY = sy;
      interaction.additive = additive;
      drawCanvas();
    }
  });

  canvas.addEventListener('mouseleave', function () {
    activeSnap = null;
    cadHover = null;
    $('cursorCoords').textContent = 'X: — · Y: —';
    drawCanvas();
  });

  window.addEventListener('mousemove', function (e) {
    if (partDrag) {
      partDrag.clientX = e.clientX;
      partDrag.clientY = e.clientY;
      if (!partDrag.active && Math.hypot(e.clientX - partDrag.startX, e.clientY - partDrag.startY) > 6) {
        partDrag.active = true;
        if (partDrag.elem) partDrag.elem.classList.add('is-dragging-src');
      }
      if (partDrag.active) {
        var crect = canvas.getBoundingClientRect();
        var inside = e.clientX >= crect.left && e.clientX <= crect.right && e.clientY >= crect.top && e.clientY <= crect.bottom;
        var pill = $('partDragPill');
        if (inside && state && state.parts && state.parts.length > 0) {
          partDrag.overCanvas = true;
          pill.hidden = true;
          var pm = getCanvasMetrics();
          var pwRaw = screenToWorld(e.clientX - crect.left, e.clientY - crect.top, pm);
          var pwSnap = snapPoint(pwRaw.x, pwRaw.y, pm);
          var dropWx = pwSnap.x, dropWy = pwSnap.y;
          if (!pwSnap.snapped && partDrag.part) {
            var hw = partDrag.part.width * 0.5, hh = partDrag.part.height * 0.5;
            var gSnapDrop = snapBoundsToGrid(dropWx - hw, dropWy - hh, dropWx + hw, dropWy + hh, pm, e.altKey, e.shiftKey);
            dropWx += gSnapDrop.dx;
            dropWy += gSnapDrop.dy;
            gridSnapGuide = (gSnapDrop.gx !== null || gSnapDrop.gy !== null) ? { gx: gSnapDrop.gx, gy: gSnapDrop.gy } : null;
          } else {
            gridSnapGuide = null;
          }
          partDrag.wx = dropWx;
          partDrag.wy = dropWy;
          $('cursorCoords').textContent = 'X: ' + fmtNum(dropWx, 1) + ' · Y: ' + fmtNum(dropWy, 1);
          drawCanvas();
        } else {
          partDrag.overCanvas = false;
          activeSnap = null;
          gridSnapGuide = null;
          pill.hidden = false;
          pill.textContent = I18N.t('js.dragPill', {
            name: partDrag.part.name,
            w: fmtNum(partDrag.part.width, 1),
            h: fmtNum(partDrag.part.height, 1)
          });
          pill.style.left = Math.min(window.innerWidth - 220, e.clientX + 14) + 'px';
          pill.style.top = Math.min(window.innerHeight - 36, e.clientY + 14) + 'px';
          drawCanvas();
        }
      }
      return;
    }

    var rect = canvas.getBoundingClientRect();
    var sx = e.clientX - rect.left;
    var sy = e.clientY - rect.top;
    var insideCanvas = e.clientX >= rect.left && e.clientX <= rect.right && e.clientY >= rect.top && e.clientY <= rect.bottom;

    if (interaction.mode === 'none') {
      if (!insideCanvas || !state || !state.layout.hasLayout) return;
      var mHover = getCanvasMetrics();
      var wHover = screenToWorld(sx, sy, mHover);
      if (freeRotate.active && drawTool === 'select' && state.layout.selectedCount > 0 && !state.layout.reviewMode) {
        var fgH = getFreeRotateHandleWorld(mHover);
        var dH = Math.hypot(sx - fgH.handleScr.x, sy - fgH.handleScr.y);
        var dP = Math.hypot(sx - fgH.pivotScr.x, sy - fgH.pivotScr.y);
        var dA = distToSegmentSq(sx, sy, fgH.pivotScr.x, fgH.pivotScr.y, fgH.handleScr.x, fgH.handleScr.y);
        var prevHover = freeRotate.hoverPart;
        if (dH <= 15 || (dP > 16 && dA <= 64)) {
          freeRotate.hoverPart = 'handle';
          activeSnap = null;
          canvas.style.cursor = 'grab';
        } else if (dP <= 15) {
          freeRotate.hoverPart = 'pivot';
          activeSnap = null;
          canvas.style.cursor = 'move';
        } else {
          freeRotate.hoverPart = null;
          var snPivH = snapPoint(wHover.x, wHover.y, mHover);
          $('cursorCoords').textContent = 'X: ' + fmtNum(snPivH.x, 1) + ' · Y: ' + fmtNum(snPivH.y, 1) + (snPivH.snapped ? ' · ' + activeSnap.label : '');
          canvas.style.cursor = 'crosshair';
        }
        if (prevHover !== freeRotate.hoverPart || freeRotate.hoverPart === null) drawCanvas();
        return;
      }
      var needsSnap = drawTool === 'line' || drawTool === 'rect' || drawTool === 'circle' || drawTool === 'arc' || drawTool === 'text' || drawTool === 'measure';
      var snHover = needsSnap ? snapPoint(wHover.x, wHover.y, mHover) : ((activeSnap = null), { x: wHover.x, y: wHover.y, snapped: false });
      $('cursorCoords').textContent = 'X: ' + fmtNum(snHover.x, 1) + ' · Y: ' + fmtNum(snHover.y, 1) + (snHover.snapped ? ' · ' + activeSnap.label : '');
      if (drawTool === 'measure') {
        var msH = findMeasureSnap(wHover.x, wHover.y, mHover);
        activeSnap = msH.snap;
        measureState.hoverCircle = msH.hoverCircle;
        var mxH = msH.snap ? msH.snap.x : wHover.x;
        var myH = msH.snap ? msH.snap.y : wHover.y;
        $('cursorCoords').textContent = 'X: ' + fmtNum(mxH, 1) + ' · Y: ' + fmtNum(myH, 1) + (msH.snap ? ' · ' + msH.snap.label : '');
        if (measureState.p1 && !measureState.locked) {
          var mpCur = { x: mxH, y: myH };
          if (e.shiftKey) {
            var maH = Math.atan2(mpCur.y - measureState.p1.y, mpCur.x - measureState.p1.x);
            var mSnH = Math.round(maH / (Math.PI / 4)) * (Math.PI / 4);
            var mLnH = Math.hypot(mpCur.x - measureState.p1.x, mpCur.y - measureState.p1.y);
            mpCur = { x: measureState.p1.x + Math.cos(mSnH) * mLnH, y: measureState.p1.y + Math.sin(mSnH) * mLnH };
          }
          measureState.p2 = mpCur;
        }
        cadHover = null;
        drawCanvas();
      } else if (drawTool === 'contour') {
        var tolCHov = Math.max(2.0, 10 / mHover.scale);
        var hCont = hitTestContour(wHover.x, wHover.y, tolCHov);
        var nextHovKey = hCont ? hCont.key : null;
        if (hCont) {
          setStatus(hCont.outer ? I18N.t('js.contourHoverOuter') : I18N.t('js.contourHoverInner'));
        }
        if (nextHovKey !== hoveredContourKey) {
          hoveredContourKey = nextHovKey;
          drawCanvas();
        }
      } else if (drawTool === 'trim' || drawTool === 'extend' || drawTool === 'split') {
        var tolH = Math.max(2, 10 / mHover.scale);
        cadHover = { tool: drawTool, wx: wHover.x, wy: wHover.y, preview: computeJsTrimOrExtendPreview(drawTool, wHover.x, wHover.y, tolH) };
        drawCanvas();
      } else if (drawTool === 'arc' && arcPoints.length > 0) {
        cadHover = { tool: 'arc', wx: snHover.x, wy: snHover.y, preview: null };
        drawCanvas();
      } else if (needsSnap) {
        cadHover = null;
        drawCanvas();
      }
      return;
    }

    if (interaction.mode === 'drawGraphic') {
      var mDraw = getCanvasMetrics();
      interaction.curX = sx; interaction.curY = sy;
      var rawCur = screenToWorld(sx, sy, mDraw);
      var snCur = snapPoint(rawCur.x, rawCur.y, mDraw);
      if (e.shiftKey && interaction.startWorld) {
        var p1s = interaction.startWorld;
        if (drawTool === 'rect') {
          var side = Math.max(Math.abs(snCur.x - p1s.x), Math.abs(snCur.y - p1s.y));
          snCur.x = p1s.x + (snCur.x < p1s.x ? -side : side);
          snCur.y = p1s.y + (snCur.y < p1s.y ? -side : side);
        } else if (drawTool === 'line') {
          var ang = Math.atan2(snCur.y - p1s.y, snCur.x - p1s.x), snA45 = Math.round(ang / (Math.PI / 4)) * (Math.PI / 4), ln = Math.hypot(snCur.x - p1s.x, snCur.y - p1s.y);
          snCur.x = p1s.x + Math.cos(snA45) * ln;
          snCur.y = p1s.y + Math.sin(snA45) * ln;
        }
      }
      interaction.curWorld = { x: snCur.x, y: snCur.y };
      $('cursorCoords').textContent = 'X: ' + fmtNum(snCur.x, 1) + ' · Y: ' + fmtNum(snCur.y, 1);
      drawCanvas();
      return;
    }
    if (interaction.mode === 'freeRotatePivot') {
      var mPiv = getCanvasMetrics();
      var rawPiv = screenToWorld(sx, sy, mPiv);
      var snPivM = snapPoint(rawPiv.x, rawPiv.y, mPiv);
      freeRotate.pivotX = snPivM.x;
      freeRotate.pivotY = snPivM.y;
      $('cursorCoords').textContent = 'X: ' + fmtNum(snPivM.x, 1) + ' · Y: ' + fmtNum(snPivM.y, 1) + (snPivM.snapped ? ' · ' + activeSnap.label : '');
      drawCanvas();
      return;
    }
    if (interaction.mode === 'freeRotateArm') {
      activeSnap = null;
      var mArm = getCanvasMetrics();
      var wArmM = screenToWorld(sx, sy, mArm);
      var curMouseAng = Math.atan2(wArmM.y - freeRotate.pivotY, wArmM.x - freeRotate.pivotX);
      var diffRad = curMouseAng - freeRotate.startMouseAngleRad;
      var prevRad = freeRotate.deltaDeg * Math.PI / 180;
      while (diffRad - prevRad > Math.PI) diffRad -= Math.PI * 2;
      while (diffRad - prevRad < -Math.PI) diffRad += Math.PI * 2;
      var deg = diffRad * 180 / Math.PI;
      freeRotate.shiftSnap = !!e.shiftKey;
      if (freeRotate.shiftSnap) deg = Math.round(deg / 5) * 5;
      freeRotate.deltaDeg = deg;
      drawCanvas();
      return;
    }
    if (interaction.mode === 'graphicDrag') {
      interaction.curX=sx; interaction.curY=sy;
      var gm=getCanvasMetrics(); interaction.dxMm=(sx-interaction.startX)/gm.scale; interaction.dyMm=-(sy-interaction.startY)/gm.scale;
      drawCanvas(); return;
    }
    if (interaction.mode === 'pan') {
      view.panX += e.clientX - interaction.startX;
      view.panY += e.clientY - interaction.startY;
      interaction.startX = e.clientX;
      interaction.startY = e.clientY;
      drawCanvas();
      return;
    }

    if (interaction.mode === 'box' || interaction.mode === 'contourBox') {
      interaction.curX = sx;
      interaction.curY = sy;
      drawCanvas();
      return;
    }

    if (interaction.mode === 'drag') {
      var m = getCanvasMetrics();
      interaction.curX = sx;
      interaction.curY = sy;
      var rawDx = (sx - interaction.startX) / m.scale;
      var rawDy = -(sy - interaction.startY) / m.scale;
      var edgeSnap = findBestEdgeSnap(rawDx, rawDy, m);
      if (edgeSnap) {
        rawDx += edgeSnap.dx;
        rawDy += edgeSnap.dy;
        edgeSnapGuide = edgeSnap.guide;
        activeSnap = { x: edgeSnap.x, y: edgeSnap.y, kind: 'edge', label: edgeSnap.label };
        gridSnapGuide = null;
      } else {
        edgeSnapGuide = null;
        activeSnap = null;
        if (interaction.selBounds) {
          var sb = interaction.selBounds;
          var gSnap = snapBoundsToGrid(sb.minX + rawDx, sb.minY + rawDy, sb.maxX + rawDx, sb.maxY + rawDy, m, e.altKey, e.shiftKey);
          rawDx += gSnap.dx;
          rawDy += gSnap.dy;
          gridSnapGuide = (gSnap.gx !== null || gSnap.gy !== null) ? { gx: gSnap.gx, gy: gSnap.gy } : null;
        } else {
          gridSnapGuide = null;
        }
      }
      interaction.dxMm = rawDx;
      interaction.dyMm = rawDy;
      var now = performance.now();
      if (now - interaction.lastPreviewCheck > 65) {
        interaction.lastPreviewCheck = now;
        act('previewDrag', { dx: interaction.dxMm, dy: interaction.dyMm });
      }
      drawCanvas();
    }
  });

  window.addEventListener('mouseup', function (e) {
    if (partDrag) {
      var pd = partDrag;
      partDrag = null;
      if (pd.elem) pd.elem.classList.remove('is-dragging-src');
      $('partDragPill').hidden = true;
      activeSnap = null;
      gridSnapGuide = null;
      if (pd.active) {
        suppressNextPartClick = true;
        setTimeout(function () { suppressNextPartClick = false; }, 60);
        if (pd.overCanvas && state && state.parts && state.parts.length > 0) {
          act('placePartFromList', { partIndex: pd.partIndex, wx: pd.wx, wy: pd.wy, center: true });
        }
        drawCanvas();
        return;
      }
    }

    if (interaction.mode === 'none') return;
    var mode = interaction.mode;
    interaction.mode = 'none';
    canvas.style.cursor = view.spaceDown ? 'grab' : 'crosshair';

    if (mode === 'pan') return;

    var rect = canvas.getBoundingClientRect();
    var sx = e.clientX - rect.left;
    var sy = e.clientY - rect.top;
    var m = getCanvasMetrics();
    if (mode === 'drawGraphic') {
      var p1 = interaction.startWorld || screenToWorld(interaction.startX, interaction.startY, m);
      var rawP2 = screenToWorld(sx, sy, m);
      var p2 = interaction.curWorld && (Math.abs(sx - interaction.curX) < 1 && Math.abs(sy - interaction.curY) < 1)
        ? { x: interaction.curWorld.x, y: interaction.curWorld.y }
        : snapPoint(rawP2.x, rawP2.y, m);
      activeSnap = null;
      var kind=drawTool==='line'?'Line':(drawTool==='circle'?'Circle':'Rectangle'), payload={kind:kind,layer:drawLayer};
      if(kind==='Circle'){payload.x1=p1.x;payload.y1=p1.y;payload.x2=Math.max(0.5,Math.hypot(p2.x-p1.x,p2.y-p1.y));payload.y2=0;}
      else { if(e.shiftKey && kind==='Rectangle'){var side=Math.max(Math.abs(p2.x-p1.x),Math.abs(p2.y-p1.y));p2.x=p1.x+(p2.x<p1.x?-side:side);p2.y=p1.y+(p2.y<p1.y?-side:side);} if(e.shiftKey && kind==='Line'){var a=Math.atan2(p2.y-p1.y,p2.x-p1.x),sn=Math.round(a/(Math.PI/4))*(Math.PI/4),ln=Math.hypot(p2.x-p1.x,p2.y-p1.y);p2.x=p1.x+Math.cos(sn)*ln;p2.y=p1.y+Math.sin(sn)*ln;} if(kind==='Rectangle'){payload.x1=Math.min(p1.x,p2.x);payload.y1=Math.min(p1.y,p2.y);payload.x2=Math.abs(p2.x-p1.x);payload.y2=Math.abs(p2.y-p1.y);} else {payload.x1=p1.x;payload.y1=p1.y;payload.x2=p2.x;payload.y2=p2.y;} }
      if(Math.hypot(p2.x-p1.x,p2.y-p1.y)>0.5) act('addGraphic',payload); drawCanvas(); return;
    }
    if (mode === 'freeRotatePivot') {
      activeSnap = null;
      drawCanvas();
      return;
    }
    if (mode === 'freeRotateArm') {
      var commitDeg = Math.round(freeRotate.deltaDeg * 100) / 100;
      if (Math.abs(commitDeg) > 0.01) {
        freeRotate.pendingCommit = true;
        freeRotate.armAngleRad = freeRotate.startArmAngleRad + commitDeg * Math.PI / 180;
        clearTimeout(freeRotate.pendingTimer);
        freeRotate.pendingTimer = setTimeout(function () {
          freeRotate.pendingCommit = false;
          freeRotate.deltaDeg = 0;
          drawCanvas();
        }, 500);
        act('rotateAround', { deg: commitDeg, pivotX: freeRotate.pivotX, pivotY: freeRotate.pivotY });
      } else {
        freeRotate.deltaDeg = 0;
        drawCanvas();
      }
      return;
    }
    if (mode === 'graphicDrag') { if(Math.abs(interaction.dxMm)>0.02||Math.abs(interaction.dyMm)>0.02) act('moveGraphic',{id:interaction.graphicId,dx:interaction.dxMm,dy:interaction.dyMm}); interaction.dxMm=0;interaction.dyMm=0;drawCanvas();return; }

    if (mode === 'contourBox') {
      var movedCPx = Math.hypot(sx - interaction.startX, sy - interaction.startY);
      if (movedCPx > 4) {
        var cp1 = screenToWorld(interaction.startX, interaction.startY, m);
        var cp2 = screenToWorld(sx, sy, m);
        selectContoursInBox(cp1.x, cp1.y, cp2.x, cp2.y, sx >= interaction.startX, interaction.additive);
      } else if (!interaction.additive) {
        selectedContours.clear();
      }
      renderContourBar();
      drawCanvas();
      return;
    }

    if (mode === 'box') {
      var movedPx = Math.hypot(sx - interaction.startX, sy - interaction.startY);
      if (movedPx > 4) {
        var p1 = screenToWorld(interaction.startX, interaction.startY, m);
        var p2 = screenToWorld(sx, sy, m);
        act('selectBox', {
          x1: p1.x, y1: p1.y, x2: p2.x, y2: p2.y,
          windowFull: sx >= interaction.startX,
          additive: interaction.additive
        });
      } else if (!interaction.additive) {
        act('selectIndices', { indices: [], activeIndex: -1 });
      }
      drawCanvas();
      return;
    }

    if (mode === 'drag') {
      gridSnapGuide = null;
      edgeSnapGuide = null;
      activeSnap = null;
      if (Math.abs(interaction.dxMm) > 0.02 || Math.abs(interaction.dyMm) > 0.02) {
        act('commitDrag', { dx: interaction.dxMm, dy: interaction.dyMm });
      }
      interaction.dxMm = 0;
      interaction.dyMm = 0;
      drawCanvas();
    }
  });

  canvas.addEventListener('wheel', function (e) {
    if (!state || !state.layout.hasLayout) return;
    e.preventDefault();
    if (e.altKey) {
      act('rotate', { deg: (e.deltaY < 0 ? 1 : -1) * (e.shiftKey ? 1 : 15), individually: false });
      return;
    }
    var rect = canvas.getBoundingClientRect();
    var sx = e.clientX - rect.left;
    var sy = e.clientY - rect.top;
    var mOld = getCanvasMetrics();
    var worldX = (sx - mOld.ox) / mOld.scale;
    var worldY = (sy - mOld.oy) / mOld.scale;
    var factor = e.deltaY < 0 ? 1.18 : (1 / 1.18);
    view.zoom = Math.max(0.35, Math.min(25, view.zoom * factor));
    var mNew = getCanvasMetrics();
    view.panX += sx - (mNew.ox + worldX * mNew.scale);
    view.panY += sy - (mNew.oy + worldY * mNew.scale);
    drawCanvas();
  }, { passive: false });

  canvas.addEventListener('dblclick', function () {
    fitSheet();
  });

  canvas.addEventListener('contextmenu', function (e) { e.preventDefault(); });

  // ── UI Rendering ────────────────────────────────────────────────
  function fmtNum(val, dec) {
    var s = Number(val || 0).toFixed(dec);
    return (window.I18N && I18N.isEn()) ? s : s.replace('.', ',');
  }

  var licenseAutoPrompted = false;
  var licenseBusy = false;

  function setLicenseBusy(flag) {
    licenseBusy = !!flag;
    ['btnLicLoadFile', 'btnLicStartTrial', 'btnLicActivate', 'btnLicRelease', 'btnLicBuy', 'btnCloseLicenseDlg', 'btnCancelLicenseDlg'].forEach(function (id) {
      if ($(id)) $(id).disabled = licenseBusy;
    });
  }

  function renderLicenseModal(errMsg) {
    var lic = state && state.license ? state.license : null;
    if (!lic) return;
    if ($('licStatusText')) $('licStatusText').textContent = lic.description || '';
    if ($('licMachineId')) $('licMachineId').value = lic.machineId || '';
    if ($('licActivateBox')) $('licActivateBox').hidden = !!lic.unlocked && !lic.isTrial;
    if ($('btnLicStartTrial')) $('btnLicStartTrial').hidden = !lic.canStartTrial;
    if ($('licReleaseBox')) $('licReleaseBox').hidden = !lic.canRelease;
    if (errMsg !== undefined && $('licErrorText')) {
      $('licErrorText').textContent = errMsg || '';
      $('licErrorText').hidden = !errMsg;
    }
  }

  function openLicenseModal(errMsg) {
    renderLicenseModal(errMsg || '');
    if ($('licenseBackdrop')) $('licenseBackdrop').hidden = false;
  }

  function closeLicenseModal() {
    if (!licenseBusy && $('licenseBackdrop')) $('licenseBackdrop').hidden = true;
  }

  function renderAll() {
    if (!state) return;
    if (freeRotate.pendingCommit) {
      freeRotate.pendingCommit = false;
      freeRotate.deltaDeg = 0;
      clearTimeout(freeRotate.pendingTimer);
    }
    $('appVersion').textContent = state.version;
    var busy = !!state.busy;
    var l = state.layout;
    var o = state.options;
    var lic = state.license;
    if (lic && $('btnLicense')) {
      $('btnLicense').textContent = lic.badge || I18N.t('js.licBadgeDefault');
      $('btnLicense').classList.toggle('is-ok', !!lic.unlocked);
      $('btnLicense').classList.toggle('is-warn', !lic.unlocked);
      if (!$('licenseBackdrop').hidden) renderLicenseModal();
      if (!lic.unlocked && !licenseAutoPrompted) {
        licenseAutoPrompted = true;
        openLicenseModal('');
      }
    }
    var upd = state.update;
    if (upd && $('btnUpdate')) {
      $('btnUpdate').hidden = false;
      $('btnUpdate').classList.toggle('is-available', !!upd.available);
      if (upd.available && upd.latestVersion) {
        $('btnUpdate').textContent = '↻ ' + upd.latestVersion;
        $('btnUpdate').title = I18N.t('hdr.updateTip');
      } else {
        $('btnUpdate').textContent = '↻';
        $('btnUpdate').title = I18N.t('hdr.checkUpdatesTip');
      }
      if (!$('updateBackdrop').hidden) renderUpdateModal();
    }

    // Header & Ribbon output buttons
    $('btnNew').disabled = busy;
    $('btnOpen').disabled = busy;
    if ($('btnOpenDrop')) $('btnOpenDrop').disabled = busy;
    $('btnAddDxf').disabled = busy;
    $('btnSave').disabled = busy || !l.hasLayout;
    $('btnEditLayers').disabled = busy || state.parts.length === 0;
    $('btnExportDxf').disabled = !l.canExport;
    $('menuExportLxds').disabled = !l.canExport;
    if ($('menuExportNsp')) $('menuExportNsp').disabled = !l.canExport;
    if ($('menuExportPwj5')) $('menuExportPwj5').disabled = !l.canExport;
    $('menuExportTable').disabled = busy || state.parts.length === 0;
    $('btnExportTable').disabled = busy || state.parts.length === 0;
    if ($('menuExportCostPdf')) $('menuExportCostPdf').disabled = busy || state.parts.length === 0;
    if ($('menuExportCostXlsx')) $('menuExportCostXlsx').disabled = busy || state.parts.length === 0;
    if ($('menuExportProductionReport')) $('menuExportProductionReport').disabled = busy || !l.hasLayout;
    if ($('btnExportGeo')) $('btnExportGeo').disabled = busy || (!l.canExport && !l.hasLayout);
    if ($('btnReportsMenu')) $('btnReportsMenu').disabled = busy || state.parts.length === 0;
    if ($('btnCostCalc')) $('btnCostCalc').disabled = busy;
    $('menuSavePng').disabled = !l.hasLayout;
    $('btnColorByPart').classList.toggle('is-on', !!o.colorByPart);
    if ($('btnMergeAllLayers')) $('btnMergeAllLayers').classList.toggle('is-on', !!o.mergeAllLayers);

    // Engraving controls (auto-collapse when disabled)
    $('chkEngraveEnabled').checked = !!o.engraveEnabled;
    $('chkEngraveEnabled').disabled = busy;
    if ($('engraveDetailsBody')) $('engraveDetailsBody').hidden = !o.engraveEnabled;
    if (document.activeElement !== $('inpEngraveMinSide')) $('inpEngraveMinSide').value = fmtNum(o.engraveMinSideMm, 0);
    if (document.activeElement !== $('inpEngraveHeight')) $('inpEngraveHeight').value = fmtNum(o.engraveTextHeightMm, 1);
    $('inpEngraveMinSide').disabled = busy || !o.engraveEnabled;
    $('inpEngraveHeight').disabled = busy || !o.engraveEnabled;
    $('sumEngrave').textContent = o.engraveEnabled
      ? I18N.t('js.engSumOn', { min: Math.round(o.engraveMinSideMm), h: fmtNum(o.engraveTextHeightMm, 1) })
      : I18N.t('js.engSumOff');

    // Auto gap/margin badge
    if ($('btnAutoGapBadge')) {
      var badge = $('btnAutoGapBadge');
      badge.classList.remove('is-manual', 'is-off');
      if (o.autoGapMargin === false) {
        badge.textContent = I18N.t('left.autoGapOff');
        badge.classList.add('is-off');
      } else if (o.autoGapMarginManual) {
        badge.textContent = I18N.t('left.autoGapManual');
        badge.classList.add('is-manual');
      } else {
        badge.textContent = I18N.t('left.autoGapOn');
      }
      badge.disabled = busy;
    }

    // Sheet options
    renderPresetSelect(o);
    if (document.activeElement !== $('inpWidth')) $('inpWidth').value = fmtNum(o.width, 0);
    if (document.activeElement !== $('inpHeight')) $('inpHeight').value = fmtNum(o.height, 0);
    if (document.activeElement !== $('inpGap')) $('inpGap').value = fmtNum(o.gap, 1);
    if (document.activeElement !== $('inpMargin')) $('inpMargin').value = fmtNum(o.margin, 1);

    document.querySelectorAll('#segAngle button').forEach(function (b) {
      b.classList.toggle('is-on', Number(b.dataset.value) === o.rotationStep);
      b.disabled = busy;
    });
    $('selEffort').value = String(o.effortIndex);
    $('selEffort').disabled = busy;

    document.querySelectorAll('[data-corner]').forEach(function (b) {
      b.classList.toggle('is-on', b.dataset.corner === o.cornerPreference);
      b.disabled = busy;
    });

    var kf = o.kitFill || { mode: 'standard', targetSheets: 1, maxKits: 0, appliedKits: 0, requestedMaxKits: 0, appliedBaseTotalQty: 0 };
    var isFillSheets = kf.mode === 'fillSheets';
    document.querySelectorAll('#segNestMode button').forEach(function (b) {
      b.classList.toggle('is-on', b.dataset.value === (isFillSheets ? 'fillSheets' : 'standard'));
      b.disabled = busy;
    });
    if ($('kitFillPanel')) $('kitFillPanel').hidden = !isFillSheets;
    if ((isFillSheets || (kf.appliedKits || 0) > 0) && $('quickOptsPanel')) $('quickOptsPanel').hidden = false;
    if ($('quickOptsSummary')) {
      var angLbl = o.rotationStep === 1 ? I18N.t('left.angleAny') : (o.rotationStep + '°');
      var effSel = $('selEffort');
      var effTxt = (effSel && effSel.selectedIndex >= 0) ? effSel.options[effSel.selectedIndex].textContent : '30 сек';
      var engTxt = o.engraveEnabled ? I18N.t('left.autoGapOn') : I18N.t('left.autoGapOff');
      $('quickOptsSummary').textContent = I18N.t('left.quickSummary', {
        ang: angLbl,
        time: effTxt.replace(/\s*\(.+\)/, ''),
        eng: o.engraveEnabled ? I18N.t('js.engSumOnShort') : I18N.t('js.engSumOff')
      });
    }
    if ($('inpTargetSheets') && document.activeElement !== $('inpTargetSheets')) $('inpTargetSheets').value = String(kf.targetSheets || 1);
    if ($('inpMaxKits') && document.activeElement !== $('inpMaxKits')) $('inpMaxKits').value = String(kf.maxKits || 0);
    if ($('inpTargetSheets')) $('inpTargetSheets').disabled = busy;
    if ($('inpMaxKits')) $('inpMaxKits').disabled = busy;
    if ($('unitMaxKits')) $('unitMaxKits').textContent = (kf.maxKits > 0) ? I18N.t('unit.kits') : I18N.t('unit.maxAuto');
    if ($('kitAppliedBar')) {
      var hasAppliedKits = (kf.appliedKits || 0) > 0;
      $('kitAppliedBar').hidden = !hasAppliedKits;
      if (hasAppliedKits && $('kitAppliedText')) {
        $('kitAppliedText').textContent = kf.requestedMaxKits > 0
          ? I18N.t('js.kitAppliedCap', { k: kf.appliedKits, max: kf.requestedMaxKits, base: kf.appliedBaseTotalQty || 0 })
          : I18N.t('js.kitApplied', { k: kf.appliedKits, base: kf.appliedBaseTotalQty || 0 });
      }
      if ($('btnResetKitBase')) $('btnResetKitBase').disabled = busy;
    }

    $('sumSheet').textContent = Math.round(o.width) + '×' + Math.round(o.height) + ' · ' + (o.rotationStep === 1 ? I18N.t('left.angleAny') : (o.rotationStep + '°')) +
      (isFillSheets ? ' · ' + I18N.t('js.sumSheetSheets', { n: kf.targetSheets || 1 }) : '');

    // Calc buttons
    $('btnOptimize').textContent = I18N.t(isFillSheets ? 'left.optimizeKits' : 'left.optimize');
    $('btnOptimize').disabled = busy;
    $('btnSimple').disabled = busy;
    $('btnStopTop').hidden = !busy;
    $('btnStopInline').hidden = !busy;
    if (!busy) {
      $('btnStopTop').disabled = false;
      $('btnStopInline').disabled = false;
    }
    var hasSelOrGraphic = (l.selectedCount > 0) || !!selectedGraphicId;
    $('ribBtnUndo').disabled = busy || !l.canUndo;
    $('ribBtnDrawUndo').disabled = busy || !l.canUndo;
    $('ribBtnCopy').disabled = busy || l.selectedCount <= 0;
    $('ribBtnPaste').disabled = busy || !l.hasClipboard;
    $('ribBtnMirror').disabled = busy || l.selectedCount <= 0;
    $('ribBtnScaleNest').disabled = busy || l.selectedCount <= 0;
    if ($('ribBtnReplicatePair')) $('ribBtnReplicatePair').disabled = busy || l.selectedCount !== 2;
    $('btnOpenScaleDlg').disabled = busy || !hasSelOrGraphic;
    $('btnExplodeTarget').disabled = busy || !hasSelOrGraphic;
    if ($('ribBtnCombine')) $('ribBtnCombine').disabled = busy || l.selectedCount < 2;
    if ($('ribBtnCoedge')) $('ribBtnCoedge').disabled = busy || l.selectedCount < 2;
    if ($('ribBtnUngroup')) $('ribBtnUngroup').disabled = busy || l.selectedCount < 1;
    if ($('ribBtnSortSmart')) $('ribBtnSortSmart').disabled = busy || !l.hasLayout;
    if ($('ribBtnSortSnakeX')) $('ribBtnSortSnakeX').disabled = busy || !l.hasLayout;
    if ($('ribBtnSortSnakeY')) $('ribBtnSortSnakeY').disabled = busy || !l.hasLayout;
    if ($('ribBtnCutFirst')) $('ribBtnCutFirst').disabled = busy || l.selectedCount < 1;
    if ($('ribBtnSimulate')) {
      $('ribBtnSimulate').disabled = busy || !l.hasLayout;
      $('ribBtnSimulate').classList.toggle('is-on', !!simState.active);
    }
    if ($('ribBtnSimQuick')) {
      $('ribBtnSimQuick').disabled = busy || !l.hasLayout;
      $('ribBtnSimQuick').classList.toggle('is-on', !!simState.active);
    }
    if ($('ribBtnExportLxds')) $('ribBtnExportLxds').disabled = !l.canExport;
    if ($('ribBtnExportNsp')) $('ribBtnExportNsp').disabled = !l.canExport;
    if ($('ribBtnExportPwj5')) $('ribBtnExportPwj5').disabled = !l.canExport;
    if (o.production && o.production.cutSpeedMmPerMin && !simState.active) {
      simState.cutSpeedMmPerMin = o.production.cutSpeedMmPerMin;
      if ($('inpSimSpeed')) $('inpSimSpeed').value = String(Math.round(simState.cutSpeedMmPerMin));
    }
    if (simState.active) {
      if (!l.hasLayout || !state.camPreview || !Array.isArray(state.camPreview.paths) || state.camPreview.paths.length === 0) {
        stopSim(true);
      } else {
        buildSimTimeline();
        updateSimUi();
      }
    }
    if (o.cam) {
      if ($('ribBtnShowCamOverlay')) $('ribBtnShowCamOverlay').classList.toggle('is-on', !!o.cam.showOverlay);
      if ($('ribBtnToggleLead')) $('ribBtnToggleLead').classList.toggle('is-on', !!o.cam.enableLead);
      if ($('ribBtnToggleKerf')) $('ribBtnToggleKerf').classList.toggle('is-on', !!o.cam.enableKerf);
      if ($('ribBtnToggleMj')) $('ribBtnToggleMj').classList.toggle('is-on', !!o.cam.enableMicrojoints);
    }
    $('btnConsolidate').disabled = busy || state.parts.length < 2;
    var chkMirrorAll = $('chkMirrorAll');
    if (chkMirrorAll) {
      var hasParts = state.parts.length > 0;
      var allMir = hasParts && state.parts.every(function (p) { return !!p.allowMirror; });
      var someMir = hasParts && state.parts.some(function (p) { return !!p.allowMirror; });
      chkMirrorAll.checked = allMir;
      chkMirrorAll.indeterminate = someMir && !allMir;
      chkMirrorAll.disabled = busy || !hasParts;
    }
    $('presetSelect').disabled = busy;
    $('inpWidth').disabled = busy;
    $('inpHeight').disabled = busy;
    if ($('ribBtnSwapXY')) $('ribBtnSwapXY').disabled = busy || l.reviewMode;
    $('inpGap').disabled = busy;
    $('inpMargin').disabled = busy;

    // Left & Right splitter widths
    if (o.leftPanelWidthPx) {
      document.documentElement.style.setProperty('--left-w', o.leftPanelWidthPx + 'px');
    }
    if (o.rightPanelWidthPx) {
      document.documentElement.style.setProperty('--right-w', o.rightPanelWidthPx + 'px');
    }

    if ($('selDefaultMaterial')) {
      var matSel = $('selDefaultMaterial');
      var matOpts = Array.isArray(o.materialOptions) && o.materialOptions.length > 0
        ? o.materialOptions
        : ['Сталь', 'Оцинкованная сталь', 'Нержавеющая сталь', 'Алюминий', 'Латунь', 'Медь', 'Титан'];
      var curKey = matOpts.join('\u0001');
      if (matSel.dataset.optsKey !== curKey) {
        matSel.innerHTML = matOpts.map(function (m) {
          return '<option value="' + escapeHtml(m) + '">' + escapeHtml(m) + '</option>';
        }).join('');
        matSel.dataset.optsKey = curKey;
      }
      matSel.value = o.defaultMaterial || 'Сталь';
    }

    renderPartsList();
    renderStockCards();
    renderUnresolvedBar();
    renderSummaryCard();
    renderSelectionBar();
    renderContourBar();
    renderSheetsSidebar();

    $('emptyDrop').hidden = state.parts.length > 0 || l.hasLayout;
    $('statusMessage').textContent = state.statusText || '';
    if ($('ribBtnShowRemnants')) $('ribBtnShowRemnants').classList.toggle('is-on', o.showRemnants !== false);
    if ($('ribBtnExportRemnants')) {
      $('ribBtnExportRemnants').classList.toggle('is-on', o.showRemnants !== false && o.cutRemnants !== false);
      $('ribBtnExportRemnants').classList.toggle('is-dim', o.showRemnants === false);
    }
    if ($('btnGridToggle')) $('btnGridToggle').classList.toggle('is-on', o.showGrid !== false);
    if ($('btnSnapGrid')) {
      $('btnSnapGrid').classList.toggle('is-on', o.showGrid !== false && o.snapToGrid !== false);
      $('btnSnapGrid').disabled = o.showGrid === false;
    }
    drawCanvas();
  }

  function renderPresetSelect(o) {
    var sel = $('presetSelect');
    var sig = o.presets.map(function (p) { return p.name + ':' + p.width + 'x' + p.height; }).join('|');
    if (sel.dataset.sig !== sig) {
      sel.dataset.sig = sig;
      sel.innerHTML = '';
      o.presets.forEach(function (p, idx) {
        var opt = document.createElement('option');
        opt.value = String(idx);
        opt.textContent = p.name;
        sel.appendChild(opt);
      });
      var customOpt = document.createElement('option');
      customOpt.value = 'custom';
      customOpt.textContent = I18N.t('js.customPreset');
      sel.appendChild(customOpt);
    }
    var matchIdx = o.presets.findIndex(function (p) {
      return Math.abs(p.width - o.width) < 0.5 && Math.abs(p.height - o.height) < 0.5;
    });
    sel.value = matchIdx >= 0 ? String(matchIdx) : 'custom';
  }

  function renderPartsList() {
    $('sumParts').textContent = I18N.t('js.sumParts', { items: state.totalPartsCount, qty: state.totalQty });
    var container = $('partsList');
    var q = partSearchTerm.trim().toLowerCase();
    var filtered = state.parts.filter(function (p) {
      return !q || p.name.toLowerCase().indexOf(q) >= 0;
    });

    if (filtered.length === 0) {
      var emptyKey = 'EMPTY|' + q + '|' + state.parts.length + '|' + (window.I18N ? I18N.lang : '');
      if (lastPartsRenderKey === emptyKey) return;
      lastPartsRenderKey = emptyKey;
      container.innerHTML = '<div class="cu-empty">' +
        (state.parts.length === 0
          ? I18N.t('js.partsEmpty')
          : I18N.t('js.partsNoMatch', { q: escapeHtml(partSearchTerm) })) +
        '</div>';
      return;
    }

    var busy = !!state.busy;
    var kfApplied = (state.options.kitFill && state.options.kitFill.appliedKits) ? state.options.kitFill.appliedKits : 0;
    var keyParts = [q, busy ? '1' : '0', state.options.colorByPart ? '1' : '0', state.options.engraveEnabled ? '1' : '0', String(kfApplied), window.I18N ? I18N.lang : ''];
    for (var k = 0; k < filtered.length; k++) {
      var fp = filtered[k];
      keyParts.push(fp.index + ':' + fp.number + ':' + fp.qty + ':' + (fp.kitBaseQty || fp.qty) + ':' + (fp.thickness || 0) + ':' + (fp.material || '') + ':' + (fp.bendCount || 0) + ':' + (fp.allowMirror ? 1 : 0) + ':' + fp.engraveStatus + ':' + fp.onSheets + ':' + fp.width + 'x' + fp.height + ':' + fp.color + ':' + fp.name);
    }
    var partsRenderKey = keyParts.join('|');
    if (partsRenderKey === lastPartsRenderKey) return;
    lastPartsRenderKey = partsRenderKey;
    var html = '';
    for (var i = 0; i < filtered.length; i++) {
      var p = filtered[i];
      var strokeCol = state.options.colorByPart ? p.color : 'var(--cu-ink)';
      var numCls = 'cn-part-num';
      var numTitle = I18N.t('js.numTitleDefault');
      if (state.options.engraveEnabled) {
        if (p.engraveStatus === 'applied') { numCls += ' is-eng'; numTitle = I18N.t('js.numTitleEngraved', { num: p.number }); }
        else { numCls += ' is-skip'; numTitle = p.engraveStatus === 'tooSmall' ? I18N.t('js.numTitleTooSmall') : I18N.t('js.numTitleNoRoom'); }
      }
      var isUnres = !p.material || p.material === 'Не указан' || p.material === 'Not specified' || !(p.thickness > 0);
      var matChipHtml = isUnres
        ? '<button type="button" class="cn-mat-chip is-warn" data-open-unres="1">' + I18N.t('left.chipSpecify') + '</button>'
        : '<button type="button" class="cn-mat-chip" data-jump-stock="' + escapeHtml((p.material || '').toUpperCase() + '|' + (Math.round(p.thickness * 1000) / 1000)) + '">' +
            escapeHtml(p.material) + ' · ' + fmtNum(p.thickness, 1) + ' ' + I18N.t('js.mmUnit') + '</button>';
      html += '<div class="cn-part-item' + (isUnres ? ' is-unresolved' : '') + '" data-part-idx="' + p.index + '">' +
        '<div class="cn-part-thumb">' +
          '<svg viewBox="' + p.svgViewBox + '" preserveAspectRatio="xMidYMid meet">' +
            (p.cutSvgPath ? '<path d="' + p.cutSvgPath + '" fill="none" stroke="' + strokeCol + '" stroke-width="1.6" vector-effect="non-scaling-stroke"/>' : '') +
            (p.engSvgPath ? '<path d="' + p.engSvgPath + '" fill="none" stroke="var(--cu-accent-ink)" stroke-width="1.2" vector-effect="non-scaling-stroke"/>' : '') +
          '</svg>' +
        '</div>' +
        '<div class="cn-part-meta">' +
          '<div class="cn-part-title-row">' +
            '<span class="' + numCls + '" title="' + numTitle + '">№ ' + p.number + '</span>' +
            '<div class="cn-part-name" title="' + escapeHtml(p.name) + '">' + escapeHtml(p.name) + '</div>' +
          '</div>' +
          '<div class="cn-part-dims">' + I18N.t('js.partDims', { w: fmtNum(p.width, 1), h: fmtNum(p.height, 1) }) +
            matChipHtml +
            (p.bendCount > 0 ? '<span class="cn-bend-chip" title="' + I18N.t('js.partBendsTip') + '">' + I18N.t('js.partBends', { n: p.bendCount }) + '</span>' : '') +
            (p.hasMultiLayer ? I18N.t('js.partMultiLayer') : '') +
            (state.options.engraveEnabled && p.engraveStatus !== 'applied' ? I18N.t('js.partNoEngr') : '') + '</div>' +
          (p.onSheets ? '<div class="cn-part-sheets">' + escapeHtml(p.onSheets) + '</div>' : '') +
          (kfApplied > 0 ? '<div class="cn-part-kit-badge">' + I18N.t('js.partKitBadge', { base: p.kitBaseQty || p.qty, k: kfApplied }) + '</div>' : '') +
        '</div>' +
        '<div class="cn-part-controls">' +
          '<div class="cn-part-field-row">' +
            '<span class="cn-part-field-lbl">' + I18N.t('js.partQtyLbl') + '</span>' +
            '<input class="cn-qty-input" type="number" min="1" max="10000" data-part-qty="' + p.index + '" value="' + p.qty + '"' + (busy ? ' disabled' : '') + '>' +
            '<button type="button" class="cu-icon-btn cn-row-del" data-part-del="' + p.index + '" title="' + I18N.t('js.delPartTip') + '"' + (busy ? ' disabled' : '') + '>✕</button>' +
          '</div>' +
          '<div class="cn-part-field-row">' +
            '<span class="cn-part-field-lbl">' + I18N.t('js.partThkLbl') + '</span>' +
            '<input class="cn-thk-input" type="number" step="0.1" min="0" max="500" title="' + I18N.t('js.partThkTip') + '" placeholder="—" data-part-thk="' + p.index + '" value="' + (p.thickness > 0 ? p.thickness : '') + '"' + (busy ? ' disabled' : '') + '>' +
            '<span class="cn-part-field-unit">' + I18N.t('js.mmUnit') + '</span>' +
          '</div>' +
          '<div class="cn-part-actions-row">' +
            '<label class="cu-switch" title="' + I18N.t('js.mirrorPartTip') + '">' +
              '<input type="checkbox" data-part-mirror="' + p.index + '"' + (p.allowMirror ? ' checked' : '') + (busy ? ' disabled' : '') + '>' +
              '<span class="cu-switch-t"></span>' + I18N.t('js.mirrorSwitch') +
            '</label>' +
          '</div>' +
        '</div>' +
      '</div>';
    }
    container.innerHTML = html;
  }

  function renderSummaryCard() {
    var l = state.layout;
    var card = $('summaryCard');
    var propBar = $('proposalBanner');

    if (state.proposal) {
      propBar.hidden = false;
      var viewingProp = !!state.proposal.viewingProposal;
      $('proposalTitle').textContent = I18N.t(viewingProp ? 'stage.proposalTitlePreview' : 'stage.proposalTitleCurrent');
      var propBaseText = I18N.t('js.proposalText', {
        sheets: state.proposal.sheets,
        parts: state.proposal.parts,
        util: fmtNum(state.proposal.utilization, 1),
        curUtil: fmtNum(state.proposal.currentUtilization, 1)
      });
      var changedSuffix = state.proposal.changedCount > 0
        ? I18N.t('js.proposalChanged', { count: state.proposal.changedCount })
        : '';
      $('proposalText').textContent = propBaseText + changedSuffix;
      var noteEl = $('proposalNote');
      if (state.proposal.note) {
        noteEl.textContent = state.proposal.note;
        noteEl.hidden = false;
      } else {
        noteEl.textContent = '';
        noteEl.hidden = true;
      }
      var toggleBtn = $('btnToggleProposalView');
      if (toggleBtn) {
        toggleBtn.textContent = I18N.t(viewingProp ? 'stage.showCurrent' : 'stage.showProposal');
      }
    } else {
      propBar.hidden = true;
    }

    card.classList.remove('is-ok', 'is-err', 'is-busy');
    if (state.busy) {
      card.classList.add('is-busy');
      $('summaryNum').textContent = state.progress.elapsed || '…';
      $('summaryTitle').textContent = (state.isSingleSheetBusy ? I18N.t('js.optSingleTitle') : I18N.t('js.optFullTitle')) +
        (state.progress.limit ? I18N.t('js.optLimit', { limit: state.progress.limit }) : '');
      $('summarySub').textContent = state.progress.stage || I18N.t('js.optPrepStage');
      return;
    }

    if (!l.hasLayout) {
      card.classList.add('is-busy');
      $('summaryNum').textContent = String(state.totalQty || 0);
      $('summaryTitle').textContent = state.parts.length > 0 ? I18N.t('js.readyTitle') : I18N.t('js.noPartsTitle');
      $('summarySub').textContent = state.parts.length > 0
        ? I18N.t('js.readySub', { items: state.totalPartsCount, qty: state.totalQty })
        : I18N.t('js.noPartsSub');
      return;
    }

    var sheet = activeSheetObj();
    if (!l.currentValid || (sheet && !sheet.valid)) {
      card.classList.add('is-err');
      $('summaryNum').textContent = '!';
      $('summaryTitle').textContent = I18N.t('js.errLayoutTitle');
      $('summarySub').textContent = (sheet && sheet.error) ? sheet.error : I18N.t('js.errLayoutFallback');
      return;
    }

    card.classList.add('is-ok');
    var kfSum = (state.options && state.options.kitFill) || {};
    var kitTail = (kfSum.appliedKits || 0) > 0
      ? (kfSum.requestedMaxKits > 0
        ? I18N.t('js.summaryKitsCap', { k: kfSum.appliedKits, max: kfSum.requestedMaxKits })
        : I18N.t('js.summaryKits', { k: kfSum.appliedKits }))
      : '';
    $('summaryNum').textContent = I18N.t('js.summarySheets', { n: l.sheetCount });
    $('summaryTitle').textContent = I18N.t('js.summaryPlaced', {
      util: fmtNum(l.utilization, 1), placed: l.placedCount, total: state.totalQty
    }) + kitTail;
    var remSqM = fmtNum((l.largestRemnantMm2 || 0) / 1e6, 2);
    $('summarySub').textContent = (l.largestRemnantMm2 > 0
      ? I18N.t('js.summaryRemnant', { sqm: remSqM, w: Math.round(l.longestEdgeMm) })
      : I18N.t('js.summaryTight')) +
      (l.occupiedFootprint ? I18N.t('js.summaryOccupied', { fp: l.occupiedFootprint }) : '');
  }

  function getSelectionBoundsWorld() {
    var sheet = activeSheetObj();
    if (!sheet || !sheet.placements) return null;
    var minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity, cnt = 0;
    for (var i = 0; i < sheet.placements.length; i++) {
      var pl = sheet.placements[i];
      if (!pl.selected) continue;
      if (pl.minX < minX) minX = pl.minX;
      if (pl.minY < minY) minY = pl.minY;
      if (pl.maxX > maxX) maxX = pl.maxX;
      if (pl.maxY > maxY) maxY = pl.maxY;
      cnt++;
    }
    if (cnt === 0 || !Number.isFinite(minX)) return null;
    var cx = (minX + maxX) * 0.5, cy = (minY + maxY) * 0.5;
    return { minX: minX, minY: minY, maxX: maxX, maxY: maxY, cx: cx, cy: cy, radius: Math.hypot(maxX - minX, maxY - minY) * 0.5 };
  }

  function getFreeRotateHandleWorld(m) {
    var b = getSelectionBoundsWorld();
    var armLenMm = Math.max(75 / m.scale, Math.min(180 / m.scale, (b ? b.radius : 60) * 0.75));
    var ang = freeRotate.armAngleRad + freeRotate.deltaDeg * Math.PI / 180;
    var hx = freeRotate.pivotX + Math.cos(ang) * armLenMm;
    var hy = freeRotate.pivotY + Math.sin(ang) * armLenMm;
    var pivotScr = worldToScreen(freeRotate.pivotX, freeRotate.pivotY, m);
    var handleScr = worldToScreen(hx, hy, m);
    return {
      armLenMm: armLenMm,
      armLenPx: Math.hypot(handleScr.x - pivotScr.x, handleScr.y - pivotScr.y),
      pivotScr: pivotScr,
      handleScr: handleScr
    };
  }

  function distToSegmentSq(px, py, x1, y1, x2, y2) {
    var dx = x2 - x1, dy = y2 - y1;
    var lenSq = dx * dx + dy * dy;
    if (lenSq <= 1e-6) return (px - x1) * (px - x1) + (py - y1) * (py - y1);
    var t = Math.max(0, Math.min(1, ((px - x1) * dx + (py - y1) * dy) / lenSq));
    var qx = x1 + t * dx, qy = y1 + t * dy;
    return (px - qx) * (px - qx) + (py - qy) * (py - qy);
  }

  function enterFreeRotate() {
    if (!state || state.busy || !state.layout || state.layout.selectedCount <= 0 || state.layout.reviewMode) return;
    if (drawTool !== 'select') setDrawTool('select');
    var b = getSelectionBoundsWorld();
    if (!b) return;
    freeRotate.active = true;
    freeRotate.pivotX = b.cx;
    freeRotate.pivotY = b.cy;
    freeRotate.armAngleRad = 0;
    freeRotate.deltaDeg = 0;
    freeRotate.hoverPart = null;
    freeRotate.pendingCommit = false;
    if ($('btnFreeRotate')) $('btnFreeRotate').classList.add('is-on');
    setStatus(I18N.t('js.freeRotStatus'));
    drawCanvas();
  }

  function exitFreeRotate() {
    if (!freeRotate.active && !freeRotate.pendingCommit) return;
    freeRotate.active = false;
    freeRotate.deltaDeg = 0;
    freeRotate.hoverPart = null;
    freeRotate.pendingCommit = false;
    clearTimeout(freeRotate.pendingTimer);
    activeSnap = null;
    if ($('btnFreeRotate')) $('btnFreeRotate').classList.remove('is-on');
    drawCanvas();
  }

  function commitCustomAngleInput() {
    var inp = $('inpCustomAngle');
    if (!inp) return;
    var raw = String(inp.value || '').trim().replace(',', '.');
    if (!raw) return;
    var deg = Number(raw);
    if (!Number.isFinite(deg) || Math.abs(deg) <= 1e-6) return;
    if (freeRotate.active) {
      freeRotate.armAngleRad += deg * Math.PI / 180;
      act('rotateAround', { deg: deg, pivotX: freeRotate.pivotX, pivotY: freeRotate.pivotY });
    } else {
      act('rotate', { deg: deg, individually: false });
    }
    inp.value = '';
    inp.blur();
    if (canvas && canvas.focus) canvas.focus();
  }

  function renderSelectionBar() {
    var l = state.layout;
    var bar = $('selectionBar');
    if (state.busy || !l.hasLayout || l.selectedCount <= 0 || drawTool === 'contour') {
      if (freeRotate.active) exitFreeRotate();
      bar.hidden = true;
      return;
    }
    if (l.reviewMode && freeRotate.active) exitFreeRotate();
    bar.hidden = false;
    $('selCountPill').textContent = I18N.t('js.selCount', { n: l.selectedCount });
    $('btnRotEach').disabled = l.selectedCount < 2;
    if ($('btnFreeRotate')) {
      $('btnFreeRotate').disabled = !!l.reviewMode;
      $('btnFreeRotate').classList.toggle('is-on', freeRotate.active);
    }
    if ($('inpCustomAngle')) $('inpCustomAngle').disabled = !!l.reviewMode;
    $('btnAlignDrop').disabled = l.selectedCount < 2;
    $('btnDistDrop').disabled = l.selectedCount < 3;
    $('btnUndoFloat').disabled = !l.canUndo;

    var tMenu = $('transferMenu');
    tMenu.innerHTML = '';
    for (var i = 0; i < state.sheets.length; i++) {
      if (i === l.activeSheet) continue;
      (function (idx, cnt) {
        var b = document.createElement('button');
        b.type = 'button';
        b.textContent = I18N.t('js.sheetItem', { n: idx + 1, c: cnt });
        b.onclick = function () { hideMenus(); act('transferToSheet', { targetSheet: idx }); };
        tMenu.appendChild(b);
      })(i, state.sheets[i].count);
    }
    if (tMenu.children.length > 0) {
      var sep = document.createElement('div');
      sep.className = 'cn-ctx-sep';
      tMenu.appendChild(sep);
    }
    var newB = document.createElement('button');
    newB.type = 'button';
    newB.textContent = I18N.t('js.newSheetItem');
    newB.onclick = function () { hideMenus(); act('transferToNewSheet'); };
    tMenu.appendChild(newB);
  }

  function rebuildCamContourIndex(m) {
    camContourIndex = [];
    var cp = m && m.camPreview ? m.camPreview : null;
    if (!cp || !Array.isArray(cp.paths)) {
      selectedContours.clear();
      hoveredContourKey = null;
      return;
    }
    var validKeys = new Set();
    for (var i = 0; i < cp.paths.length; i++) {
      var p = cp.paths[i];
      if (!p || p.kind !== 'cut' || !p.closed || p.pi == null || p.ci == null || p.pi < 0 || p.ci < 0) continue;
      var pts = p.pts;
      if (!pts || pts.length < 4) continue;
      var minX = Infinity, minY = Infinity, maxX = -Infinity, maxY = -Infinity;
      for (var k = 0; k + 1 < pts.length; k += 2) {
        var x = pts[k], y = pts[k + 1];
        if (x < minX) minX = x;
        if (y < minY) minY = y;
        if (x > maxX) maxX = x;
        if (y > maxY) maxY = y;
      }
      var key = p.pi + ':' + p.ci;
      validKeys.add(key);
      camContourIndex.push({
        key: key,
        pi: p.pi,
        ci: p.ci,
        outer: !!p.outer,
        overridden: !!p.overridden,
        pts: pts,
        lead: p.lead || null,
        minX: minX,
        minY: minY,
        maxX: maxX,
        maxY: maxY,
        block: p.block || ''
      });
    }
    selectedContours.forEach(function (_, key) {
      if (!validKeys.has(key)) selectedContours.delete(key);
    });
    if (hoveredContourKey && !validKeys.has(hoveredContourKey)) hoveredContourKey = null;
  }

  function pointToSegDist(px, py, ax, ay, bx, by) {
    var dx = bx - ax, dy = by - ay;
    var l2 = dx * dx + dy * dy;
    if (l2 <= 1e-12) return Math.hypot(px - ax, py - ay);
    var t = Math.max(0, Math.min(1, ((px - ax) * dx + (py - ay) * dy) / l2));
    return Math.hypot(px - (ax + t * dx), py - (ay + t * dy));
  }

  function hitTestContour(wx, wy, tolMm) {
    var best = null;
    var bestD = tolMm;
    for (var i = 0; i < camContourIndex.length; i++) {
      var item = camContourIndex[i];
      if (wx < item.minX - tolMm || wx > item.maxX + tolMm || wy < item.minY - tolMm || wy > item.maxY + tolMm) continue;
      var pts = item.pts;
      var nPairs = Math.floor(pts.length / 2);
      if (nPairs < 2) continue;
      var minD = Infinity;
      for (var j = 0; j < nPairs; j++) {
        var k0 = j * 2;
        var k1 = ((j + 1) % nPairs) * 2;
        var d = pointToSegDist(wx, wy, pts[k0], pts[k0 + 1], pts[k1], pts[k1 + 1]);
        if (d < minD) minD = d;
      }
      if (minD <= bestD) {
        bestD = minD;
        best = item;
      }
    }
    return best;
  }

  function segIntersectsBox(ax, ay, bx, by, minX, minY, maxX, maxY) {
    if (Math.max(ax, bx) < minX || Math.min(ax, bx) > maxX || Math.max(ay, by) < minY || Math.min(ay, by) > maxY) return false;
    if ((ax >= minX && ax <= maxX && ay >= minY && ay <= maxY) || (bx >= minX && bx <= maxX && by >= minY && by <= maxY)) return true;
    var dx = bx - ax, dy = by - ay;
    var t0 = 0, t1 = 1;
    var checks = [[-dx, ax - minX], [dx, maxX - ax], [-dy, ay - minY], [dy, maxY - ay]];
    for (var i = 0; i < 4; i++) {
      var p = checks[i][0], q = checks[i][1];
      if (Math.abs(p) < 1e-12) {
        if (q < 0) return false;
      } else {
        var r = q / p;
        if (p < 0) { if (r > t1) return false; if (r > t0) t0 = r; }
        else { if (r < t0) return false; if (r < t1) t1 = r; }
      }
    }
    return t0 <= t1;
  }

  function selectContoursInBox(x1, y1, x2, y2, windowFull, additive) {
    var bMinX = Math.min(x1, x2), bMaxX = Math.max(x1, x2);
    var bMinY = Math.min(y1, y2), bMaxY = Math.max(y1, y2);
    if (!additive) selectedContours.clear();
    for (var i = 0; i < camContourIndex.length; i++) {
      var item = camContourIndex[i];
      if (windowFull) {
        if (item.minX >= bMinX && item.maxX <= bMaxX && item.minY >= bMinY && item.maxY <= bMaxY) {
          selectedContours.set(item.key, { pi: item.pi, ci: item.ci });
        }
      } else {
        if (item.maxX < bMinX || item.minX > bMaxX || item.maxY < bMinY || item.minY > bMaxY) continue;
        var pts = item.pts;
        var nPairs = Math.floor(pts.length / 2);
        var hit = false;
        for (var j = 0; j < nPairs; j++) {
          var k0 = j * 2, k1 = ((j + 1) % nPairs) * 2;
          if (segIntersectsBox(pts[k0], pts[k0 + 1], pts[k1], pts[k1 + 1], bMinX, bMinY, bMaxX, bMaxY)) {
            hit = true;
            break;
          }
        }
        if (hit) selectedContours.set(item.key, { pi: item.pi, ci: item.ci });
      }
    }
  }

  function contourSummaryText() {
    var total = 0, outCnt = 0, inCnt = 0;
    for (var i = 0; i < camContourIndex.length; i++) {
      var c = camContourIndex[i];
      if (!selectedContours.has(c.key)) continue;
      total++;
      if (c.outer) outCnt++; else inCnt++;
    }
    if (total <= 0) return I18N.t('stage.contourHint');
    return I18N.t('js.contourSelSummary', { n: total, out: outCnt, inn: inCnt });
  }

  function renderContourBar() {
    var bar = $('contourBar');
    if (!bar) return;
    var l = state ? state.layout : null;
    if (!state || state.busy || !l || !l.hasLayout || drawTool !== 'contour') {
      bar.hidden = true;
      return;
    }
    bar.hidden = false;
    var hasSel = selectedContours.size > 0;
    $('contourCountPill').textContent = contourSummaryText();
    $('btnContourOuter').disabled = !hasSel || !!l.reviewMode;
    $('btnContourInner').disabled = !hasSel || !!l.reviewMode;
    $('btnContourFlip').disabled = !hasSel || !!l.reviewMode;
    $('btnContourReset').disabled = !hasSel || !!l.reviewMode;
    $('btnContourUndo').disabled = !l.canUndo;
  }

  function applySelectedContoursType(mode) {
    if (selectedContours.size === 0) return;
    var items = [];
    selectedContours.forEach(function (v) { items.push({ pi: v.pi, ci: v.ci }); });
    var allCopies = $('chkContourAllCopies') ? !!$('chkContourAllCopies').checked : false;
    act('setContoursType', { mode: mode, items: items, applyAllCopies: allCopies });
  }

  function renderSheetsSidebar() {
    var sheets = state.sheets || [];
    $('sheetsHeader').textContent = I18N.t('js.sheetsHeader', { n: Math.max(1, sheets.length) });
    var portraitSheetsLabel = document.getElementById('portraitSheetsLabel');
    if (portraitSheetsLabel) portraitSheetsLabel.textContent = I18N.t('js.sheetsHeader', { n: Math.max(1, sheets.length) });
    var list = $('sheetsList');
    list.innerHTML = '';
    var c = themeColors();
    var busy = !!state.busy;

    if (sheets.length === 0) {
      var emptyCard = document.createElement('div');
      emptyCard.className = 'cn-sheet-card is-on';
      emptyCard.innerHTML = '<div class="cn-sheet-card-head"><span class="cn-sheet-card-title">' + I18N.t('js.sheetOne') + '</span><span class="cu-pill is-muted">' + I18N.t('js.emptyBadge') + '</span></div>' +
        '<div class="cn-sheet-mini"></div>';
      list.appendChild(emptyCard);
    } else {
      for (var i = 0; i < sheets.length; i++) {
        (function (sh) {
          var card = document.createElement('div');
          var isOn = sh.index === state.layout.activeSheet;
          card.className = 'cn-sheet-card' + (isOn ? ' is-on' : '') + (sh.valid ? '' : ' is-err');

          var head = document.createElement('div');
          head.className = 'cn-sheet-card-head';
          var title = document.createElement('span');
          title.className = 'cn-sheet-card-title';
          title.textContent = I18N.t('js.sheetTitle', { n: sh.index + 1 });
          var pill = document.createElement('span');
          pill.className = 'cu-pill' + (!sh.valid ? ' is-err' : (sh.count === 0 ? ' is-muted' : ''));
          pill.textContent = sh.valid ? (fmtNum(sh.utilization, 0) + '%') : I18N.t('js.errorBadge');

          var moreBtn = document.createElement('button');
          moreBtn.type = 'button';
          moreBtn.className = 'cu-icon-btn cn-sheet-more';
          moreBtn.textContent = '⋮';
          moreBtn.title = I18N.t('js.sheetMoreTip');
          moreBtn.onclick = function (ev) {
            ev.stopPropagation();
            var r = moreBtn.getBoundingClientRect();
            openSheetContextMenu(r.left, r.bottom + 2, sh);
          };

          head.appendChild(title);
          head.appendChild(pill);
          head.appendChild(moreBtn);
          card.appendChild(head);

          var swSh = sh.sheetWidth || state.layout.sheetWidth || 3000;
          var shSh = sh.sheetHeight || state.layout.sheetHeight || 1500;
          var isPortrait = shSh > swSh;
          var mini = document.createElement('canvas');
          mini.className = 'cn-sheet-mini' + (isPortrait ? ' is-portrait' : '');
          mini.width = 360;
          mini.height = isPortrait ? 312 : 180;
          card.appendChild(mini);
          drawMiniSheet(mini, sh, c);

          var meta = document.createElement('div');
          meta.className = 'cn-sheet-card-meta';
          meta.innerHTML = '<span>' + I18N.t('js.sheetMetaCount', { n: sh.count }) + '</span><span>' +
            (sh.count > 0 ? sh.occupiedW + '×' + sh.occupiedH : I18N.t('js.emptyBadge')) + '</span>' +
            '<label class="cn-sheet-thk-wrap" title="' + I18N.t('js.sheetThkTip') + '" onclick="event.stopPropagation()">' +
              '<span>t</span>' +
              '<input class="cn-thk-input cn-sheet-thk-inp" type="number" step="0.1" min="0" max="500" placeholder="—" data-sheet-thk="' + sh.index + '" value="' + (sh.thicknessMm > 0 ? sh.thicknessMm : '') + '"' + (busy ? ' disabled' : '') + '>' +
              '<span>' + I18N.t('js.mmUnit') + '</span>' +
            '</label>';
          card.appendChild(meta);

          card.onclick = function () { act('selectSheet', { sheet: sh.index }); };
          card.oncontextmenu = function (ev) {
            ev.preventDefault();
            openSheetContextMenu(ev.clientX, ev.clientY, sh);
          };
          list.appendChild(card);
        })(sheets[i]);
      }
    }

    var addBtn = document.createElement('button');
    addBtn.type = 'button';
    addBtn.className = 'cn-add-sheet-circle';
    addBtn.id = 'btnAddSheetCircle';
    addBtn.textContent = '+';
    addBtn.title = I18N.t('js.addSheetTip');
    addBtn.disabled = busy || !state.layout.hasLayout;
    addBtn.onclick = function () { act('createSheet'); };
    list.appendChild(addBtn);
  }

  function drawMiniSheet(mini, sh, c) {
    var mctx = mini.getContext('2d');
    var sw = sh.sheetWidth || state.layout.sheetWidth || 3000;
    var shH = sh.sheetHeight || state.layout.sheetHeight || 1500;
    var w = mini.width, h = mini.height;
    mctx.clearRect(0, 0, w, h);
    var sc = Math.min((w - 12) / sw, (h - 10) / shH);
    var ox = (w - sw * sc) / 2;
    var oy = (h - shH * sc) / 2;

    mctx.save();
    mctx.translate(ox, oy);
    mctx.scale(sc, sc);
    mctx.fillStyle = c.surface;
    mctx.fillRect(0, 0, sw, shH);
    mctx.strokeStyle = c.lineStrong;
    mctx.lineWidth = 1.5 / sc;
    mctx.strokeRect(0, 0, sw, shH);

    var colorByPart = state.options.colorByPart;
    var partsArr = state.parts;
    for (var i = 0; i < sh.placements.length; i++) {
      var pl = sh.placements[i];
      var v = variantCache.get(pl.variant);
      if (!v || !v.cutPath) continue;
      mctx.save();
      mctx.translate(pl.x, shH - pl.y);
      mctx.fillStyle = (colorByPart && pl.partIndex >= 0 && partsArr[pl.partIndex])
        ? partsArr[pl.partIndex].fillColor
        : c.accentSoft;
      if (v.cutFillPath) mctx.fill(v.cutFillPath, 'evenodd');
      mctx.strokeStyle = sh.valid ? c.ink : c.err;
      mctx.lineWidth = 1 / sc;
      mctx.stroke(v.cutPath);
      mctx.restore();
    }
    mctx.restore();
  }

  // ── Context Menus ───────────────────────────────────────────────
  function hideMenus() {
    $('ctxMenu').hidden = true;
    ['openProjectMenu', 'exportGeoMenu', 'reportsMenu', 'osnapPopover'].forEach(function (id) {
      var menu = $(id);
      if (!menu) return;
      menu.hidden = true;
      if (menu._cnPortalParent) {
        var parent = menu._cnPortalParent;
        var next = menu._cnPortalNextSibling;
        parent.insertBefore(menu, next && next.parentNode === parent ? next : null);
        menu._cnPortalParent = null;
        menu._cnPortalNextSibling = null;
        menu.classList.remove('cn-menu-portal');
        menu.style.removeProperty('left');
        menu.style.removeProperty('top');
        menu.style.removeProperty('right');
      }
    });
    $('alignMenu').hidden = true;
    $('distMenu').hidden = true;
    $('transferMenu').hidden = true;
  }

  function showDropdownPortal(btn, menu) {
    menu._cnPortalParent = menu.parentNode;
    menu._cnPortalNextSibling = menu.nextSibling;
    menu.classList.add('cn-menu-portal');
    document.body.appendChild(menu);
    menu.hidden = false;

    var anchor = btn.getBoundingClientRect();
    var bounds = menu.getBoundingClientRect();
    var margin = 8;
    var left = Math.max(margin, Math.min(anchor.left, window.innerWidth - bounds.width - margin));
    var top = anchor.bottom + 4;
    if (top + bounds.height > window.innerHeight - margin) {
      top = Math.max(margin, anchor.top - bounds.height - 4);
    }
    menu.style.left = left + 'px';
    menu.style.top = top + 'px';
    menu.style.right = 'auto';
  }

  function showCtxAt(x, y, items) {
    var menu = $('ctxMenu');
    menu.innerHTML = '';
    items.forEach(function (it) {
      if (it.sep) {
        var s = document.createElement('div');
        s.className = 'cn-ctx-sep';
        menu.appendChild(s);
        return;
      }
      if (it.title) {
        var t = document.createElement('div');
        t.className = 'cn-ctx-title';
        t.textContent = it.title;
        menu.appendChild(t);
        return;
      }
      var b = document.createElement('button');
      b.type = 'button';
      if (it.danger) b.className = 'cn-ctx-danger';
      b.textContent = it.label;
      b.disabled = !!it.disabled;
      b.onclick = function () { hideMenus(); it.run(); };
      menu.appendChild(b);
    });
    menu.hidden = false;
    var mw = menu.offsetWidth || 210, mh = menu.offsetHeight || 240;
    menu.style.left = Math.max(8, Math.min(window.innerWidth - mw - 8, x)) + 'px';
    menu.style.top = Math.max(8, Math.min(window.innerHeight - mh - 8, y)) + 'px';
  }

  function openCanvasContextMenu(x, y, hitIdx) {
    var l = state.layout;
    var canEdit = !state.busy && !l.reviewMode;
    var sh = activeSheetObj();
    var items = [];

    if (hitIdx >= 0 && sh && sh.placements[hitIdx]) {
      var pl = sh.placements[hitIdx];
      var part = pl.partIndex >= 0 ? state.parts[pl.partIndex] : null;
      var header = l.selectedCount <= 1 && part
        ? I18N.t('js.ctxSelDims', { name: part.name, w: fmtNum(part.width, 1), h: fmtNum(part.height, 1) })
        : I18N.t('js.ctxSelCount', { n: l.selectedCount });
      items.push({ title: header });
      items.push({ sep: true });
      for (var s = 0; s < state.sheets.length; s++) {
        if (s === l.activeSheet) continue;
        (function (idx, cnt) {
          items.push({ label: I18N.t('js.ctxMoveToSheet', { n: idx + 1, c: cnt }), disabled: !canEdit, run: function () { act('transferToSheet', { targetSheet: idx }); } });
        })(s, state.sheets[s].count);
      }
      items.push({ label: I18N.t('js.ctxMoveToNew'), disabled: !canEdit, run: function () { act('transferToNewSheet'); } });
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxRot90R'), disabled: !canEdit, run: function () { act('rotate', { deg: -90 }); } });
      items.push({ label: I18N.t('js.ctxRot90L'), disabled: !canEdit, run: function () { act('rotate', { deg: 90 }); } });
      items.push({ label: I18N.t('js.ctxRot15'), disabled: !canEdit, run: function () { act('rotate', { deg: 15 }); } });
      if (l.selectedCount > 1) {
        items.push({ label: I18N.t('js.ctxRotEach90'), disabled: !canEdit, run: function () { act('rotate', { deg: -90, individually: true }); } });
      }
      items.push({ label: I18N.t('js.ctxFreeRot'), disabled: !canEdit, run: function () { enterFreeRotate(); } });
      items.push({ label: I18N.t('js.ctxMirror'), disabled: !canEdit, run: function () { act('mirror'); } });
      items.push({ label: I18N.t('js.ctxSelectContours'), disabled: !canEdit, run: function () { setDrawTool('contour'); } });
      if (l.selectedCount === 2) {
        items.push({ label: I18N.t('js.ctxReplicatePair'), disabled: !canEdit, run: function () { act('replicatePair'); } });
      }
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxCopy'), run: function () { act('copy'); } });
      items.push({ label: I18N.t('js.ctxCut'), disabled: !canEdit, run: function () { act('cut'); } });
      items.push({ label: I18N.t('js.ctxPaste'), disabled: !canEdit || !l.hasClipboard, run: function () { act('paste'); } });
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxFitSel'), run: fitSelection });
      if (pl.partIndex >= 0) {
        items.push({ label: I18N.t('js.ctxFindInList'), run: function () { focusPartRow(pl.partIndex); } });
      }
    } else {
      if (l.hasClipboard) {
        items.push({ label: I18N.t('js.ctxPaste'), disabled: !canEdit, run: function () { act('paste'); } });
        items.push({ sep: true });
      }
      items.push({ label: I18N.t('js.ctxSelectAll'), run: function () { act('selectAll'); } });
      items.push({ label: I18N.t('js.ctxFitSheet'), run: fitSheet });
      items.push({ label: I18N.t('js.ctxRotSheet'), disabled: !canEdit, run: function () { if (simState.active) stopSim(true); act('rotateSheet', { clockwise: true }); } });
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxAddSheet'), disabled: !canEdit, run: function () { act('createSheet'); } });
    }
    if (l.canUndo) {
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxUndo'), disabled: !canEdit, run: function () { act('undo'); } });
    }
    showCtxAt(x, y, items);
  }

  function openContourContextMenu(x, y) {
    var l = state.layout;
    var canEdit = !state.busy && !l.reviewMode;
    var hasSel = selectedContours.size > 0;
    var items = [
      { title: contourSummaryText() },
      { sep: true },
      { label: I18N.t('js.ctxContourOuter'), disabled: !canEdit || !hasSel, run: function () { applySelectedContoursType('outer'); } },
      { label: I18N.t('js.ctxContourInner'), disabled: !canEdit || !hasSel, run: function () { applySelectedContoursType('inner'); } },
      { label: I18N.t('js.ctxContourFlip'), disabled: !canEdit || !hasSel, run: function () { applySelectedContoursType('flip'); } },
      { label: I18N.t('js.ctxContourReset'), disabled: !canEdit || !hasSel, run: function () { applySelectedContoursType('reset'); } }
    ];
    if (l.canUndo) {
      items.push({ sep: true });
      items.push({ label: I18N.t('js.ctxUndo'), disabled: !canEdit, run: function () { act('undo'); } });
    }
    items.push({ sep: true });
    items.push({ label: I18N.t('stage.contourExitTip'), run: function () { setDrawTool('select'); } });
    showCtxAt(x, y, items);
  }

  function openSheetContextMenu(x, y, sh) {
    var canEdit = !state.busy && !state.layout.reviewMode;
    showCtxAt(x, y, [
      { title: I18N.t('js.ctxSheetTitle', { n: sh.index + 1, c: sh.count }) },
      { sep: true },
      { label: I18N.t('js.ctxOptSheet'), disabled: !canEdit || sh.count < 2, run: function () { act('optimizeSheet', { sheet: sh.index }); } },
      { label: I18N.t('js.ctxExpDxf'), disabled: state.busy || sh.count === 0, run: function () { act('exportSingleSheet', { sheet: sh.index }); } },
      { label: I18N.t('js.ctxExpNsp'), disabled: state.busy || sh.count === 0, run: function () { act('exportSingleSheetNsp', { sheet: sh.index }); } },
      { label: I18N.t('js.ctxExpPwj5'), disabled: state.busy || sh.count === 0, run: function () { act('exportSingleSheetPwj5', { sheet: sh.index }); } },
      { sep: true },
      {
        label: I18N.t('js.ctxDelSheet'),
        danger: true,
        disabled: !canEdit || state.sheets.length <= 1,
        run: function () {
          if (sh.count === 0) {
            act('deleteSheet', { sheet: sh.index });
            return;
          }
          var dest = sh.index > 0 ? sh.index : 2;
          openConfirm(
            I18N.t('js.delSheetTitle', { n: sh.index + 1 }),
            I18N.t('js.delSheetBody', { c: sh.count, dest: dest }),
            I18N.t('js.delSheetOk'),
            function () { act('deleteSheet', { sheet: sh.index }); }
          );
        }
      }
    ]);
  }

  function focusPartRow(partIdx) {
    var list = $('partsList');
    var rows = document.querySelectorAll('.cn-part-item');
    rows.forEach(function (r) {
      var on = Number(r.dataset.partIdx) === partIdx;
      r.classList.toggle('is-on', on);
      if (on && list) {
        var top = r.offsetTop - list.offsetTop;
        var bottom = top + r.offsetHeight;
        if (top < list.scrollTop) list.scrollTop = top;
        else if (bottom > list.scrollTop + list.clientHeight) list.scrollTop = bottom - list.clientHeight;
      }
    });
  }

  // ── Drawers: Settings & Layers ──────────────────────────────────
  var DEFAULT_FN_TEMPLATES = [
    '{thk}мм_{mat}_{qty}шт_{name}',
    '({qty}){name}({bends}g{thk})',
    '{name}_{mat}_t{thk}_{qty}шт',
    '{name}-{mat}-s{thk}-{qty}pcs',
    '{name}_{thk}мм_{qty}шт',
    '{name}_{mat}_{thk}мм_{qty}шт',
    '{qty}шт_{name}_{mat}_{thk}мм',
    '{name} ({qty}шт) {mat} {thk}мм',
    '{name}_t{thk}_{bends}г_{qty}шт',
    '{name}_{qty}шт_t{thk}',
    '{mat}_{thk}мм_{name}_x{qty}',
    '{name}({qty})',
    '({thk}){name}({bends}g{bendlen})_{qty}'
  ];

  function getFnTemplateCatalog() {
    return (state && state.options && state.options.fileNameTemplateCatalog) || [];
  }

  function describeFnTemplate(tpl) {
    var cat = getFnTemplateCatalog();
    var isEn = window.I18N && I18N.lang === 'en';
    for (var i = 0; i < cat.length; i++) {
      if (cat[i].template === tpl) {
        return {
          desc: isEn ? cat[i].descEn : cat[i].descRu,
          example: cat[i].example || ''
        };
      }
    }
    var parts = [];
    if (tpl.indexOf('{name}') >= 0) parts.push(I18N.t('set.tokName'));
    if (tpl.indexOf('{mat}') >= 0 || tpl.indexOf('{material}') >= 0) parts.push(I18N.t('set.tokMat'));
    if (tpl.indexOf('{thk}') >= 0 || tpl.indexOf('{thickness}') >= 0) parts.push(I18N.t('set.tokThk'));
    if (tpl.indexOf('{qty}') >= 0 || tpl.indexOf('{quantity}') >= 0) parts.push(I18N.t('set.tokQty'));
    if (tpl.indexOf('{bends}') >= 0) parts.push(I18N.t('set.tokBends'));
    if (tpl.indexOf('{bendlen}') >= 0) parts.push(I18N.t('set.tokBendLen'));
    var desc = parts.length > 0 ? parts.join(' · ') : I18N.t('js.fnCustomDesc');
    var ex = tpl
      .replace(/\{name\}/gi, 'Кронштейн')
      .replace(/\{mat(?:erial)?\}/gi, 'Сталь')
      .replace(/\{thk\}|\{thickness\}/gi, '2')
      .replace(/\{qty\}|\{quantity\}/gi, '10')
      .replace(/\{bends\}/gi, '2')
      .replace(/\{bendlen\}/gi, '120') + '.dxf';
    if (tpl.toLowerCase().indexOf('regex:') === 0) ex = '';
    return { desc: desc, example: ex };
  }

  function setSettingsTab(tab) {
    if (!tab) tab = 'import';
    document.querySelectorAll('#settingsTabs [data-set-tab]').forEach(function (b) {
      b.classList.toggle('is-on', b.dataset.setTab === tab);
    });
    if ($('setPaneImport')) $('setPaneImport').hidden = tab !== 'import';
    if ($('setPaneNames')) $('setPaneNames').hidden = tab !== 'names';
    if ($('setPaneNest')) $('setPaneNest').hidden = tab !== 'nest';
    if ($('setPaneExport')) $('setPaneExport').hidden = tab !== 'export';
    if ($('setPaneUi')) $('setPaneUi').hidden = tab !== 'ui';
    if ($('setPaneMcp')) $('setPaneMcp').hidden = tab !== 'mcp';
  }

  var mcpClientFormat = 'claude';

  function buildMcpConfigSnippet(serverPath, fmt) {
    var p = serverPath || 'Consysto.Nesting.Mcp.exe';
    if (fmt === 'codex') {
      var escaped = p.replace(/\\/g, '\\\\').replace(/"/g, '\\"');
      return '[mcp_servers.consysto-nesting]\ncommand = "' + escaped + '"\n';
    }
    if (fmt === 'headless') {
      return JSON.stringify({
        mcpServers: {
          'consysto-nesting': {
            command: p,
            args: ['--headless']
          }
        }
      }, null, 2);
    }
    return JSON.stringify({
      mcpServers: {
        'consysto-nesting': {
          command: p
        }
      }
    }, null, 2);
  }

  function renderMcpSettingsUi() {
    var m = (state && state.mcp) || {};
    var badge = $('mcpStatusBadge');
    if (badge) {
      badge.textContent = I18N.t(m.running ? 'js.mcpRunning' : 'js.mcpStopped');
      badge.classList.toggle('is-on', !!m.running);
      badge.classList.toggle('is-off', !m.running);
    }
    if ($('mcpPipeName')) $('mcpPipeName').textContent = m.pipeName || '';
    if ($('inpMcpPath')) $('inpMcpPath').value = m.serverPath || '';
    if ($('mcpMissingWarn')) $('mcpMissingWarn').hidden = !!m.serverFound;
    if ($('mcpConfigCode')) $('mcpConfigCode').textContent = buildMcpConfigSnippet(m.serverPath || '', mcpClientFormat);
    if ($('segMcpClient')) {
      $('segMcpClient').querySelectorAll('button[data-value]').forEach(function (b) {
        b.classList.toggle('is-on', b.dataset.value === mcpClientFormat);
      });
    }
  }

  function copyPlainText(text, statusKey) {
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).catch(function () {});
    }
    try {
      var ta = document.createElement('textarea');
      ta.value = text;
      ta.style.position = 'fixed';
      ta.style.left = '-9999px';
      document.body.appendChild(ta);
      ta.select();
      document.execCommand('copy');
      document.body.removeChild(ta);
    } catch (ex) {}
    setStatus(I18N.t(statusKey));
  }

  var fnBuilderBlocks = [
    { type: 'tok', value: '{thk}' },
    { type: 'lit', value: 'мм' },
    { type: 'lit', value: '_' },
    { type: 'tok', value: '{mat}' },
    { type: 'lit', value: '_' },
    { type: 'tok', value: '{qty}' },
    { type: 'lit', value: 'шт' },
    { type: 'lit', value: '_' },
    { type: 'tok', value: '{name}' }
  ];
  var fnBuilderEditIndex = -1;
  var fnDragPayload = null;

  function tokDisplayLabel(tok) {
    switch (tok.toLowerCase()) {
      case '{name}': return I18N.t('set.tokName');
      case '{mat}': case '{material}': return I18N.t('set.tokMat');
      case '{thk}': case '{thickness}': return I18N.t('set.tokThk');
      case '{qty}': case '{quantity}': return I18N.t('set.tokQty');
      case '{bends}': return I18N.t('set.tokBends');
      case '{bendlen}': return I18N.t('set.tokBendLen');
      default: return tok;
    }
  }

  function parseTemplateToBlocks(tpl) {
    var out = [];
    var s = String(tpl || '');
    var rx = /(\{[a-z]+\})/gi;
    var last = 0;
    var m;
    while ((m = rx.exec(s)) !== null) {
      if (m.index > last) pushLitChunks(out, s.slice(last, m.index));
      out.push({ type: 'tok', value: m[1].toLowerCase() });
      last = rx.lastIndex;
    }
    if (last < s.length) pushLitChunks(out, s.slice(last));
    return out;
  }

  function pushLitChunks(out, txt) {
    var buf = '';
    for (var i = 0; i < txt.length; i++) {
      var ch = txt[i];
      if (ch === '_' || ch === '-' || ch === '(' || ch === ')' || ch === ' ') {
        if (buf) { out.push({ type: 'lit', value: buf }); buf = ''; }
        out.push({ type: 'lit', value: ch });
      } else {
        buf += ch;
      }
    }
    if (buf) out.push({ type: 'lit', value: buf });
  }

  function blocksToTemplate(blocks) {
    return (blocks || []).map(function (b) { return b.value || ''; }).join('');
  }

  function blocksToPreview(blocks) {
    var raw = blocksToTemplate(blocks);
    if (!raw) return '—';
    var isEn = window.I18N && I18N.lang === 'en';
    return raw
      .replace(/\{name\}/gi, isEn ? 'Bracket' : 'Кронштейн')
      .replace(/\{mat(?:erial)?\}/gi, isEn ? 'AISI304' : 'Сталь')
      .replace(/\{thk\}|\{thickness\}/gi, '3')
      .replace(/\{qty\}|\{quantity\}/gi, '10')
      .replace(/\{bends\}/gi, '2')
      .replace(/\{bendlen\}/gi, '120') + '.dxf';
  }

  function renderFnBuilder() {
    var canvas = $('fnBuilderCanvas');
    if (!canvas) return;
    canvas.innerHTML = '';
    if (fnBuilderBlocks.length === 0) {
      var emp = document.createElement('span');
      emp.className = 'cn-fn-canvas-empty';
      emp.textContent = I18N.t('js.fnCanvasEmpty');
      canvas.appendChild(emp);
    } else {
      fnBuilderBlocks.forEach(function (b, idx) {
        var node = document.createElement('div');
        node.className = 'cn-fn-node ' + (b.type === 'tok' ? 'is-tok' : 'is-sep');
        node.draggable = true;
        node.dataset.bidx = String(idx);

        if (b.type === 'tok') {
          var lbl = document.createElement('span');
          lbl.textContent = tokDisplayLabel(b.value);
          node.title = b.value;
          node.appendChild(lbl);
        } else if (b.value === '_' || b.value === '-' || b.value === '(' || b.value === ')' || b.value === ' ') {
          var sep = document.createElement('span');
          sep.textContent = b.value === ' ' ? '␣' : b.value;
          node.appendChild(sep);
        } else {
          var ed = document.createElement('input');
          ed.type = 'text';
          ed.className = 'cn-fn-node-edit';
          ed.value = b.value;
          ed.style.width = Math.max(24, Math.min(90, (b.value.length + 1) * 8)) + 'px';
          ed.draggable = false;
          ed.addEventListener('input', function () {
            fnBuilderBlocks[idx].value = ed.value;
            ed.style.width = Math.max(24, Math.min(90, (ed.value.length + 1) * 8)) + 'px';
            updateFnBuilderPreview();
          });
          node.appendChild(ed);
        }

        var del = document.createElement('button');
        del.type = 'button';
        del.className = 'cn-fn-node-del';
        del.textContent = '×';
        del.addEventListener('click', function (ev) {
          ev.stopPropagation();
          fnBuilderBlocks.splice(idx, 1);
          renderFnBuilder();
        });
        node.appendChild(del);
        canvas.appendChild(node);
      });
    }
    updateFnBuilderPreview();
  }

  function updateFnBuilderPreview() {
    var raw = blocksToTemplate(fnBuilderBlocks);
    if ($('fnBuilderPreviewName')) $('fnBuilderPreviewName').textContent = blocksToPreview(fnBuilderBlocks);
    if ($('fnBuilderRawCode')) $('fnBuilderRawCode').textContent = raw || '—';
    if ($('btnAddFnTemplate')) {
      $('btnAddFnTemplate').textContent = fnBuilderEditIndex >= 0
        ? I18N.t('js.fnSaveBuilder', { n: fnBuilderEditIndex + 1 })
        : I18N.t('js.fnAddToList');
    }
  }

  function renderFnTemplates() {
    var box = $('fnTemplatesList');
    if (!box) return;
    box.innerHTML = '';
    var list = settingsDraft.fileNameTemplates || [];
    list.forEach(function (tpl, idx) {
      var info = describeFnTemplate(tpl);
      var card = document.createElement('div');
      card.className = 'cn-fn-tpl-card';
      card.innerHTML =
        '<div class="cn-fn-tpl-row">' +
          '<span class="cn-fn-tpl-num">' + (idx + 1) + '</span>' +
          '<input type="text" data-fn-idx="' + idx + '" value="' + escapeHtml(tpl) + '">' +
          '<button type="button" class="cu-icon-btn" data-fn-edit="' + idx + '" title="' + escapeHtml(I18N.t('js.fnEditInBuilder')) + '">✎</button>' +
          '<button type="button" class="cu-icon-btn" data-fn-up="' + idx + '" title="' + escapeHtml(I18N.t('js.fnMoveUp')) + '"' + (idx === 0 ? ' disabled' : '') + '>↑</button>' +
          '<button type="button" class="cu-icon-btn" data-fn-down="' + idx + '" title="' + escapeHtml(I18N.t('js.fnMoveDown')) + '"' + (idx === list.length - 1 ? ' disabled' : '') + '>↓</button>' +
          (info.example ? '<button type="button" class="cu-icon-btn" data-fn-try="' + escapeHtml(info.example) + '" title="' + escapeHtml(I18N.t('js.fnTryExample')) + '">▶</button>' : '') +
          '<button type="button" class="cu-icon-btn" data-fn-del="' + idx + '" title="' + escapeHtml(I18N.t('js.delRowTip')) + '">✕</button>' +
        '</div>' +
        '<div class="cn-fn-tpl-desc">' + escapeHtml(info.desc) +
          (info.example ? ' · <code>' + escapeHtml(info.example) + '</code>' : '') +
        '</div>';
      box.appendChild(card);
    });
  }

  function collectFnTemplatesFromDom() {
    if (!$('fnTemplatesList')) return;
    var next = [];
    $('fnTemplatesList').querySelectorAll('input[data-fn-idx]').forEach(function (inp) {
      var v = (inp.value || '').trim();
      if (v) next.push(v);
    });
    settingsDraft.fileNameTemplates = next;
  }

  function runFnTemplateTest() {
    if (!$('inpFnTestSample')) return;
    var sample = ($('inpFnTestSample').value || '').trim();
    if (!sample) {
      if ($('fnTestOut')) $('fnTestOut').textContent = '—';
      return;
    }
    collectFnTemplatesFromDom();
    act('testFileNameTemplate', {
      sampleName: sample,
      templates: settingsDraft.fileNameTemplates || []
    });
  }

  function openSettings(initialTab) {
    if (!state) return;
    var o = state.options;
    settingsDraft.presets = o.presets.map(function (p) { return { name: p.name, width: p.width, height: p.height }; });
    settingsDraft.themeMode = o.themeMode || 'system';
    settingsDraft.language = o.language || 'auto';
    settingsDraft.fileNameTemplates = (o.fileNameTemplates && o.fileNameTemplates.length > 0)
      ? o.fileNameTemplates.slice()
      : DEFAULT_FN_TEMPLATES.slice();
    if ($('chkAutoParseNames')) $('chkAutoParseNames').checked = o.autoParseFileNames !== false;
    if ($('chkMergeAllLayers')) $('chkMergeAllLayers').checked = !!o.mergeAllLayers;
    if ($('chkSoftDxfImport')) $('chkSoftDxfImport').checked = o.softDxfImport !== false;
    $('chkMergeImport').checked = !!o.mergeOnImport;
    $('chkColorByPartSet').checked = !!o.colorByPart;
    $('inpStitchTol').value = fmtNum(o.stitchTol, 3);
    $('inpDupTol').value = fmtNum(o.dupTol, 3);
    $('selDefaultCorner').value = o.cornerPreference || 'Auto';
    $('chkLxdsPortrait').checked = o.lxdsRotateToPortrait !== false;
    $('selLxdsEngraveChannel').value = String(o.lxdsEngraveChannelPort || 2);
    if ($('selPwj5Origin')) $('selPwj5Origin').value = String(o.pwj5OriginCorner != null ? o.pwj5OriginCorner : 0);
    $('chkShowRemnants').checked = o.showRemnants !== false;
    $('chkCutRemnants').checked = o.cutRemnants !== false;
    if ($('chkAutoUpdate')) $('chkAutoUpdate').checked = !(state.update && state.update.autoCheck === false);
    if ($('setUpdateVersionHint')) {
      var curV = (state.update && state.update.currentVersion) || state.version || '—';
      $('setUpdateVersionHint').textContent = I18N.t('js.updCurrentVer').replace('{v}', curV);
    }
    syncRemnantSettingsUi();
    $('inpMinRemnantDim').value = fmtNum(o.minRemnantDim != null ? o.minRemnantDim : 100, 0);
    $('chkShowGrid').checked = o.showGrid !== false;
    $('inpGridMultiple').value = String(o.gridMultiple || 5);
    $('chkSnapToGrid').checked = o.snapToGrid !== false;
    if ($('chkSnapToEdges')) $('chkSnapToEdges').checked = o.snapToEdges !== false;
    if ($('selSetLaserPower')) $('selSetLaserPower').value = String(o.laserPowerKw != null ? o.laserPowerKw : 3);
    if ($('selSetAssistGas')) $('selSetAssistGas').value = String(o.assistGas != null ? o.assistGas : 0);
    if ($('inpSetDynamicsFactor')) $('inpSetDynamicsFactor').value = String(o.dynamicsFactor != null ? o.dynamicsFactor : 1.2);
    if ($('chkAutoGapMargin')) $('chkAutoGapMargin').checked = o.autoGapMargin !== false;
    renderAutoGapRulesTable(o);
    updateGridStepHint();
    var m = (state && state.mcp) || {};
    if ($('chkMcpEnabled')) $('chkMcpEnabled').checked = m.enabled !== false;
    if ($('chkMcpDirect')) $('chkMcpDirect').checked = !!m.allowDirectControl;
    renderMcpSettingsUi();

    document.querySelectorAll('#segThemeMode button').forEach(function (b) {
      b.classList.toggle('is-on', b.dataset.value === settingsDraft.themeMode);
    });
    document.querySelectorAll('#segLangMode button').forEach(function (b) {
      b.classList.toggle('is-on', (b.dataset.lang || b.dataset.value) === settingsDraft.language);
    });
    renderSettingsPresets();
    renderFnTemplates();
    fnBuilderEditIndex = -1;
    renderFnBuilder();
    renderCadList();
    setSettingsTab(typeof initialTab === 'string' ? initialTab : 'import');
    Caramel.refresh();
    if (window.I18N) I18N.localizePalettes();
    $('settingsBackdrop').hidden = false;
  }

  function renderAutoGapRulesTable(o) {
    var body = $('autoGapRulesBody');
    if (!body) return;
    var rules = (o && Array.isArray(o.autoGapMarginRules)) ? o.autoGapMarginRules : [];
    var thk = (o && o.detectedThicknessMm > 0) ? o.detectedThicknessMm : 0;
    var isEn = window.I18N && I18N.lang === 'en';
    var matchedIdx = -1;
    if (thk > 0) {
      for (var i = 0; i < rules.length; i++) {
        if (thk <= rules[i].maxThickness + 1e-6) { matchedIdx = i; break; }
      }
    }
    body.innerHTML = rules.map(function (r, idx) {
      var lbl = isEn ? r.rangeEn : r.rangeRu;
      return '<tr' + (idx === matchedIdx ? ' class="is-active"' : '') + '>' +
        '<td>' + escapeHtml(lbl) + '</td>' +
        '<td class="num">' + fmtNum(r.gap, 1) + '</td>' +
        '<td class="num">' + fmtNum(r.margin, 1) + '</td>' +
      '</tr>';
    }).join('');
  }

  function renderSettingsPresets() {
    var body = $('presetsBody');
    body.innerHTML = '';
    settingsDraft.presets.forEach(function (p, idx) {
      var tr = document.createElement('tr');
      tr.innerHTML =
        '<td><input data-pr-name="' + idx + '" value="' + escapeHtml(p.name) + '"></td>' +
        '<td class="num">' + Math.round(p.width) + '</td>' +
        '<td class="num">' + Math.round(p.height) + '</td>' +
        '<td><button type="button" class="cu-icon-btn" data-pr-del="' + idx + '" title="' + I18N.t('js.delRowTip') + '">✕</button></td>';
      body.appendChild(tr);
    });
  }

  function renderCadList() {
    var box = $('cadList');
    box.innerHTML = '';
    (state.cad || []).forEach(function (c) {
      var wrap = document.createElement('div');
      wrap.className = 'cn-cad-vendor';
      wrap.innerHTML = '<b>' + escapeHtml(c.vendor) + ':</b> ' + escapeHtml(c.status);
      (c.products || []).forEach(function (pr) {
        var sub = document.createElement('div');
        sub.className = 'cn-cad-prod';
        sub.textContent = '• ' + pr;
        wrap.appendChild(sub);
      });
      box.appendChild(wrap);
    });
  }

  function openLayerModal(msg) {
    layerModalState = {
      requestId: msg.requestId,
      viewBox: msg.viewBox,
      isSingleFileEdit: !!msg.isSingleFileEdit,
      layers: msg.layers.map(function (l) {
        return { name: l.name, count: l.count, operation: l.operation, svgD: l.svgD };
      })
    };
    $('layersFileName').textContent = msg.fileName || '';
    $('wrapBatchApply').hidden = !!msg.isSingleFileEdit;
    $('chkLayerBatch').checked = false;
    $('layersErrorBox').hidden = true;
    renderLayerModal();
    $('layersBackdrop').hidden = false;
  }

  function renderLayerModal() {
    if (!layerModalState) return;
    var list = $('layersTable');
    var ops = [
      { id: 0, label: I18N.t('js.opUnassigned') },
      { id: 1, label: I18N.t('js.opCut') },
      { id: 2, label: I18N.t('js.opEngrave') },
      { id: 3, label: I18N.t('js.opBend') },
      { id: 4, label: I18N.t('js.opIgnore') }
    ];
    list.innerHTML = '';
    var counts = [0, 0, 0, 0, 0];
    var svg = $('layersPreviewSvg');
    svg.setAttribute('viewBox', layerModalState.viewBox);
    var svgHtml = '';

    layerModalState.layers.forEach(function (layer, idx) {
      counts[layer.operation] = (counts[layer.operation] || 0) + layer.count;
      var row = document.createElement('div');
      row.className = 'cn-layer-row';
      var top = document.createElement('div');
      top.className = 'cn-layer-row-top';
      top.innerHTML = '<b>' + escapeHtml(layer.name) + '</b><span class="cu-muted">' + I18N.t('js.layerElems', { n: layer.count }) + '</span>';
      row.appendChild(top);

      var seg = document.createElement('div');
      seg.className = 'cu-seg';
      ops.forEach(function (op) {
        var b = document.createElement('button');
        b.type = 'button';
        b.textContent = op.label;
        if (layer.operation === op.id) b.className = 'is-on';
        b.onclick = function () {
          layer.operation = op.id;
          $('layersErrorBox').hidden = true;
          renderLayerModal();
        };
        seg.appendChild(b);
      });
      row.appendChild(seg);
      list.appendChild(row);

      if (layer.svgD) {
        var stroke = 'var(--cu-ink-3)';
        var dash = '';
        var opAlpha = '1';
        if (layer.operation === 1) stroke = 'var(--cu-ink)';
        else if (layer.operation === 2) stroke = 'var(--cu-accent)';
        else if (layer.operation === 3) { stroke = 'var(--cu-sel)'; dash = ' stroke-dasharray="4 3"'; }
        else if (layer.operation === 4) { stroke = 'var(--cu-line-strong)'; opAlpha = '0.35'; }
        svgHtml += '<path d="' + layer.svgD + '" fill="none" stroke="' + stroke + '" stroke-width="1.4" vector-effect="non-scaling-stroke"' + dash + ' opacity="' + opAlpha + '"/>';
      }
    });

    svg.innerHTML = svgHtml;
    $('layersSummaryText').textContent = I18N.t('js.layerSummary', {
      cut: counts[1], engr: counts[2], bend: counts[3], ign: counts[4], un: counts[0]
    });
  }

  function openConfirm(title, body, okText, onOk) {
    $('confirmTitle').textContent = title;
    $('confirmBody').textContent = body;
    $('btnConfirmOk').textContent = okText || I18N.t('js.confirmOk');
    confirmCallback = onOk;
    $('confirmBackdrop').hidden = false;
  }

  function escapeHtml(s) {
    return String(s || '').replace(/[&<>"']/g, function (ch) {
      return ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' })[ch];
    });
  }

  // ── Host Events ─────────────────────────────────────────────────
  Caramel.on('state', function (m) {
    state = m;
    syncSnapUi();
    if (window.I18N && m && m.options && m.options.resolvedLang) {
      I18N.setLang(m.options.resolvedLang);
    }
    var activeGraphicSheet = m && m.layout ? m.layout.activeSheet : -1;
    var activeGraphicList = m && m.sheets && m.sheets[activeGraphicSheet] ? (m.sheets[activeGraphicSheet].graphics || []) : [];
    if (selectedGraphicId && (selectedGraphicSheetIndex !== activeGraphicSheet || !activeGraphicList.some(function (g) { return g.id === selectedGraphicId; }))) { selectedGraphicId = null; selectedGraphicSheetIndex = -1; }
    rebuildVariantPaths(m.variants, !!m.clearVariants);
    rebuildCamContourIndex(m);
    renderAll();
    if (m.fitRequest) fitSheet();
    else if (m.fitSelectionRequest) fitSelection();
  });

  Caramel.on('dragPreview', function (m) {
    interaction.dragValid = !!m.valid;
    if (interaction.mode === 'drag') drawCanvas();
  });

  Caramel.on('progress', function (m) {
    if (!state || !state.busy) return;
    state.progress = { elapsed: m.elapsed, limit: m.limit, stage: m.stage };
    state.isSingleSheetBusy = !!m.isSingleSheet;
    state.statusText = m.statusText || '';
    renderSummaryCard();
    $('statusMessage').textContent = state.statusText;
  });

  Caramel.on('layerModal', openLayerModal);

  Caramel.on('layerModalError', function (m) {
    $('layersErrorText').textContent = m.message || I18N.t('js.layerErrFallback');
    $('layersErrorBox').hidden = false;
  });

  var toastHideTimer = null;
  Caramel.on('toast', function (m) {
    if (m.text) $('statusMessage').textContent = m.text;
    var tb = $('toastBanner');
    if (tb && m.text) {
      tb.textContent = m.text;
      tb.classList.toggle('is-warn', m.kind === 'warn');
      tb.hidden = false;
      if (toastHideTimer) clearTimeout(toastHideTimer);
      toastHideTimer = setTimeout(function () { tb.hidden = true; }, m.kind === 'warn' ? 5200 : 3200);
    }
  });

  function syncRemnantSettingsUi() {
    var show = $('chkShowRemnants') && $('chkShowRemnants').checked;
    if ($('chkCutRemnants')) $('chkCutRemnants').disabled = !show;
    if ($('lblCutRemnants')) $('lblCutRemnants').style.opacity = show ? '' : '.52';
  }
  if ($('chkShowRemnants')) $('chkShowRemnants').onchange = syncRemnantSettingsUi;

  Caramel.on('openLicenseModal', function (m) {
    licenseAutoPrompted = true;
    openLicenseModal(m && m.message ? m.message : '');
  });

  Caramel.on('fileNameTestResult', function (m) {
    var out = $('fnTestOut');
    if (!out || !m || !m.result) return;
    var r = m.result;
    var parts = [];
    if (r.material) parts.push(I18N.t('js.fnMat') + ': ' + r.material);
    if (r.thicknessMm != null) parts.push(I18N.t('js.fnThk') + ': ' + r.thicknessMm + ' мм');
    if (r.quantity != null) parts.push(I18N.t('js.fnQty') + ': ' + r.quantity);
    if (r.bendCount != null) parts.push(I18N.t('js.fnBends') + ': ' + r.bendCount);
    if (r.totalBendLengthMm != null) parts.push(I18N.t('js.fnBendLen') + ': ' + r.totalBendLengthMm + ' мм');
    if (r.matchedTemplate) parts.push('[' + r.matchedTemplate + ']');
    out.textContent = parts.length > 0 ? parts.join(' · ') : I18N.t('js.fnNoMatch');
  });

  Caramel.on('licenseResult', function (m) {
    setLicenseBusy(false);
    if (m && m.keyText && $('licKeyInput')) $('licKeyInput').value = m.keyText;
    if (m && m.ok) {
      if ($('licErrorText')) $('licErrorText').hidden = true;
      if (m.message) $('statusMessage').textContent = m.message;
      if (m.closeModal) closeLicenseModal();
      else renderLicenseModal('');
    } else if (m && m.message) {
      renderLicenseModal(m.message);
    }
  });

  Caramel.on('costEstimate', function (m) {
    if (!m || !m.report) return;
    costState.report = m.report;
    if (m.settings) {
      costState.settings = m.settings;
      costState.draftRates = (m.settings.priceList || []).map(function (r) {
        return {
          material: r.material || '',
          thicknessMm: Number(r.thicknessMm || 0),
          cutPricePerMeter: Number(r.cutPricePerMeter || 0),
          piercePrice: Number(r.piercePrice || 0),
          metalPricePerKg: Number(r.metalPricePerKg || 0),
          metalPricePerM2: Number(r.metalPricePerM2 || 0),
          bendPrice: Number(r.bendPrice || 0)
        };
      });
    }
    if (m.reportHeader !== undefined) costState.reportHeader = m.reportHeader;
    if (Array.isArray(m.companies)) costState.companies = m.companies;
    renderCostModal();
  });

  Caramel.on('theme', function () {
    var bootStyle = document.getElementById('cn-boot-custom');
    if (bootStyle && bootStyle.parentNode) bootStyle.parentNode.removeChild(bootStyle);
  });
  Caramel.on('cu:palette', function () { drawCanvas(); if (state) renderSheetsSidebar(); });
  if ($('inpCustomAngle')) {
    $('inpCustomAngle').addEventListener('keydown', function (e) {
      if (e.key === 'Enter') {
        e.preventDefault();
        e.stopPropagation();
        commitCustomAngleInput();
      } else if (e.key === 'Escape') {
        e.preventDefault();
        e.stopPropagation();
        this.value = '';
        this.blur();
      }
    });
  }
  document.documentElement.addEventListener('cu:palette', function () {
    drawCanvas();
    if (state) renderSheetsSidebar();
  });

  // ── UI Event Wiring ─────────────────────────────────────────────
  document.addEventListener('click', function (e) {
    if (!e.target.closest('.cn-dropdown-wrap') && !e.target.closest('.cn-ctx-menu') && !e.target.closest('.cn-sheet-more')) {
      hideMenus();
    }
    var a = e.target.closest('[data-act]');
    if (a && !a.disabled) {
      var actName = a.dataset.act;
      if ((actName === 'optimize' || actName === 'simpleNest') && state && Array.isArray(state.unresolvedParts) && state.unresolvedParts.length > 0) {
        openUnresolvedModal(actName);
        return;
      }
      if (actName === 'newProject' && state && (state.parts.length > 0 || state.layout.hasLayout)) {
        openConfirm(I18N.t('js.newProjTitle'), I18N.t('js.newProjBody'), I18N.t('js.newProjOk'), function () {
          act('newProject');
        });
        return;
      }
      if (actName === 'optimize' && state && state.layout.hasLayout) {
        openConfirm(I18N.t('js.optCfmTitle'), I18N.t('js.optCfmBody'), I18N.t('js.optCfmOk'), function () {
          act('optimize');
        });
        return;
      }
      if (actName === 'stopOptimize') {
        if ($('btnStopTop')) $('btnStopTop').disabled = true;
        if ($('btnStopInline')) $('btnStopInline').disabled = true;
      }
      act(actName);
      return;
    }

    var rotB = e.target.closest('[data-rot]');
    if (rotB && !rotB.disabled) { act('rotate', { deg: Number(rotB.dataset.rot), individually: false }); return; }
    var rotEachB = e.target.closest('[data-rot-each]');
    if (rotEachB && !rotEachB.disabled) { act('rotate', { deg: Number(rotEachB.dataset.rotEach), individually: true }); return; }
    if (e.target.closest('#btnFreeRotate')) {
      if (freeRotate.active) exitFreeRotate();
      else enterFreeRotate();
      return;
    }
    var alignB = e.target.closest('[data-align]');
    if (alignB) { hideMenus(); act('align', { mode: alignB.dataset.align }); return; }
    var distB = e.target.closest('[data-dist]');
    if (distB) { hideMenus(); act('distribute', { axis: distB.dataset.dist }); return; }

    var cornerB = e.target.closest('[data-corner]');
    if (cornerB && !cornerB.disabled) {
      act('setCorner', { corner: cornerB.dataset.corner });
      return;
    }

    var delPart = e.target.closest('[data-part-del]');
    if (delPart) {
      e.stopPropagation();
      act('removePart', { partIndex: Number(delPart.dataset.partDel) });
      return;
    }

    var partItem = e.target.closest('.cn-part-item');
    if (partItem && !e.target.closest('input,label,button')) {
      if (suppressNextPartClick) return;
      var idx = Number(partItem.dataset.partIdx);
      focusPartRow(idx);
      act('highlightPart', { partIndex: idx, zoom: true });
      return;
    }

    var prDel = e.target.closest('[data-pr-del]');
    if (prDel) {
      if (settingsDraft.presets.length > 1) {
        settingsDraft.presets.splice(Number(prDel.dataset.prDel), 1);
        renderSettingsPresets();
      }
    }
  });

  document.addEventListener('dblclick', function (e) {
    var partItem = e.target.closest('.cn-part-item');
    if (partItem && !e.target.closest('input,label,button')) {
      act('highlightPart', { partIndex: Number(partItem.dataset.partIdx), zoom: true });
    }
  });

  // Left panel form controls
  function sendSheetOptions() {
    var w = Caramel.parseNum($('inpWidth').value);
    var h = Caramel.parseNum($('inpHeight').value);
    var g = Caramel.parseNum($('inpGap').value);
    var m = Caramel.parseNum($('inpMargin').value);
    if (w === null || h === null || g === null || m === null) return;
    act('setSheetOptions', {
      width: Math.max(100, Math.min(10000, w)),
      height: Math.max(100, Math.min(10000, h)),
      gap: Math.max(0, Math.min(500, g)),
      margin: Math.max(0, Math.min(500, m))
    });
  }

  ['inpWidth', 'inpHeight', 'inpGap', 'inpMargin'].forEach(function (id) {
    $(id).addEventListener('change', sendSheetOptions);
  });

  function sendEngravingOptions() {
    var minSide = Caramel.parseNum($('inpEngraveMinSide').value);
    var h = Caramel.parseNum($('inpEngraveHeight').value);
    act('setEngraving', {
      enabled: !!$('chkEngraveEnabled').checked,
      minSideMm: minSide === null ? 15 : Math.max(0, Math.min(2000, minSide)),
      textHeightMm: h === null ? 7 : Math.max(3, Math.min(40, h))
    });
  }
  $('chkEngraveEnabled').addEventListener('change', sendEngravingOptions);
  $('inpEngraveMinSide').addEventListener('change', sendEngravingOptions);
  $('inpEngraveHeight').addEventListener('change', sendEngravingOptions);

  $('presetSelect').addEventListener('change', function () {
    if (this.value === 'custom' || !state) return;
    var p = state.options.presets[Number(this.value)];
    if (!p) return;
    $('inpWidth').value = fmtNum(p.width, 0);
    $('inpHeight').value = fmtNum(p.height, 0);
    sendSheetOptions();
  });

  $('segAngle').addEventListener('cu:change', function (e) {
    act('setOptimizeParams', { rotationStep: Number(e.detail.value), effortIndex: Number($('selEffort').value) });
  });
  $('selEffort').addEventListener('change', function () {
    var activeAngle = document.querySelector('#segAngle button.is-on');
    act('setOptimizeParams', { rotationStep: Number(activeAngle ? activeAngle.dataset.value : 90), effortIndex: Number(this.value) });
  });

  function sendKitFillOptions(overrideMode) {
    var activeModeBtn = document.querySelector('#segNestMode button.is-on');
    var mode = overrideMode || (activeModeBtn ? activeModeBtn.dataset.value : 'standard');
    var ts = Caramel.parseNum($('inpTargetSheets').value);
    var mk = Caramel.parseNum($('inpMaxKits').value);
    var targetSheets = ts === null ? 1 : Math.max(1, Math.min(100, Math.round(ts)));
    var maxKits = mk === null ? 0 : Math.max(0, Math.min(1000, Math.round(mk)));
    if ($('unitMaxKits')) $('unitMaxKits').textContent = maxKits > 0 ? I18N.t('unit.kits') : I18N.t('unit.maxAuto');
    act('setKitFillOptions', { mode: mode, targetSheets: targetSheets, maxKits: maxKits });
  }
  if ($('segNestMode')) {
    $('segNestMode').addEventListener('cu:change', function (e) {
      var m = (e.detail && e.detail.value) ? e.detail.value : 'standard';
      if ($('kitFillPanel')) $('kitFillPanel').hidden = (m !== 'fillSheets');
      sendKitFillOptions(m);
    });
  }
  if ($('inpTargetSheets')) $('inpTargetSheets').addEventListener('change', function () { sendKitFillOptions(); });
  if ($('inpMaxKits')) $('inpMaxKits').addEventListener('change', function () { sendKitFillOptions(); });

  $('inpPartSearch').addEventListener('input', function () {
    partSearchTerm = this.value || '';
    if (state) renderPartsList();
  });

  var chkMirrorAllEl = $('chkMirrorAll');
  if (chkMirrorAllEl) {
    chkMirrorAllEl.addEventListener('change', function () {
      act('setAllPartMirror', { allow: !!this.checked });
    });
  }

  document.addEventListener('change', function (e) {
    var qtyInp = e.target.closest('[data-part-qty]');
    if (qtyInp) {
      var q = parseInt(qtyInp.value, 10);
      if (!isNaN(q) && q >= 1 && q <= 10000) {
        act('setPartQty', { partIndex: Number(qtyInp.dataset.partQty), qty: q });
      } else if (state) {
        renderPartsList();
      }
      return;
    }
    var thkInp = e.target.closest('[data-part-thk]');
    if (thkInp) {
      var thk = parseFloat(thkInp.value);
      act('setPartThickness', { partIndex: Number(thkInp.dataset.partThk), thicknessMm: (!isNaN(thk) && thk > 0) ? thk : 0 });
      return;
    }
    var shThkInp = e.target.closest('[data-sheet-thk]');
    if (shThkInp) {
      var sthk = parseFloat(shThkInp.value);
      act('setSheetThickness', { sheetIndex: Number(shThkInp.dataset.sheetThk), thicknessMm: (!isNaN(sthk) && sthk > 0) ? sthk : 0 });
      return;
    }
    var mirInp = e.target.closest('[data-part-mirror]');
    if (mirInp) {
      act('setPartMirror', { partIndex: Number(mirInp.dataset.partMirror), allow: !!mirInp.checked });
      return;
    }
    var prName = e.target.closest('[data-pr-name]');
    if (prName) {
      var i = Number(prName.dataset.prName);
      if (settingsDraft.presets[i] && prName.value.trim()) {
        settingsDraft.presets[i].name = prName.value.trim();
      }
    }
  });

  $('btnColorByPart').onclick = function () { act('toggleColorByPart'); };
  if ($('btnMergeAllLayers')) $('btnMergeAllLayers').onclick = function () { act('toggleMergeAllLayers'); };
  $('ribBtnFitSheet').onclick = fitSheet;
  $('ribBtnFitSel').onclick = fitSelection;
  if ($('ribBtnSwapXY')) $('ribBtnSwapXY').onclick = function () {
    if (simState.active) stopSim(true);
    act('rotateSheet', { clockwise: true });
  };
  $('btnMirrorSel').onclick = function () { act('mirror'); };

  var activeStockKey = '';
  var editingStockKey = '';
  var pendingActionAfterResolve = '';

  function switchLeftTab(tab) {
    if ($('tabLeftParts')) $('tabLeftParts').classList.toggle('is-on', tab === 'parts');
    if ($('tabLeftStock')) $('tabLeftStock').classList.toggle('is-on', tab === 'stock');
    if ($('leftPaneParts')) $('leftPaneParts').hidden = tab !== 'parts';
    if ($('leftPaneStock')) $('leftPaneStock').hidden = tab !== 'stock';
  }

  function renderUnresolvedBar() {
    var unres = (state && Array.isArray(state.unresolvedParts)) ? state.unresolvedParts : [];
    var groups = (state && Array.isArray(state.stockGroups)) ? state.stockGroups : [];
    if ($('badgePartsCount')) $('badgePartsCount').textContent = String((state && state.totalPartsCount) || 0);
    if ($('badgeStockCount')) $('badgeStockCount').textContent = String(groups.length);
    if ($('badgeUnresolvedTab')) {
      $('badgeUnresolvedTab').hidden = unres.length === 0;
      $('badgeUnresolvedTab').textContent = '⚠ ' + unres.length;
    }
    if ($('unresolvedBanner')) $('unresolvedBanner').hidden = unres.length === 0;
    if ($('unresolvedTitle')) $('unresolvedTitle').textContent = I18N.t('left.unresTitle', { n: unres.length });
  }

  function renderStockCards() {
    var list = $('stockCardsList');
    if (!list) return;
    var groups = (state && Array.isArray(state.stockGroups)) ? state.stockGroups : [];
    if (groups.length === 0) {
      list.innerHTML = '<div class="cu-empty">' + I18N.t('left.stockEmpty') + '</div>';
      return;
    }
    if (!groups.some(function (g) { return g.key === activeStockKey; })) activeStockKey = groups[0].key;
    list.innerHTML = groups.map(function (g) {
      var isOn = g.key === activeStockKey;
      var angTxt = g.rotationStep === 1 ? I18N.t('left.angleAny') : (g.rotationStep + '°');
      return '<div class="cn-stock-card' + (isOn ? ' is-active' : '') + '" data-stock-key="' + escapeHtml(g.key) + '">' +
        '<div class="cn-stock-head">' +
          '<span class="cn-stock-title">' + escapeHtml(g.material) + ' · ' + fmtNum(g.thicknessMm, 1) + ' ' + I18N.t('js.mmUnit') + '</span>' +
          '<span class="cn-stock-count">' + I18N.t('js.sumParts', { items: g.partCount, qty: g.totalQty }) + '</span>' +
        '</div>' +
        '<div class="cn-stock-specs">' +
          '<span>' + I18N.t('stock.sheetLbl') + ': <b>' + Math.round(g.width) + '×' + Math.round(g.height) + '</b></span>' +
          '<span>' + I18N.t('stock.angLbl') + ': <b>' + escapeHtml(angTxt) + '</b></span>' +
          '<span>' + I18N.t('left.gap') + ': <b>' + fmtNum(g.gap, 1) + '</b></span>' +
          '<span>' + I18N.t('left.margin') + ': <b>' + fmtNum(g.margin, 1) + '</b>' + (g.autoGapMargin ? ' (' + I18N.t('left.autoGapOn') + ')' : '') + '</span>' +
        '</div>' +
        '<div class="cn-stock-foot">' +
          '<span>' + I18N.t('stock.dblHint') + '</span>' +
          '<button type="button" class="cu-btn cu-btn-sm" data-edit-stock="' + escapeHtml(g.key) + '">✎ ' + I18N.t('stock.editBtn') + '</button>' +
        '</div>' +
      '</div>';
    }).join('');
  }

  function openStockEditModal(key) {
    if (!state || !Array.isArray(state.stockGroups)) return;
    var g = state.stockGroups.find(function (x) { return x.key === key; });
    if (!g) return;
    editingStockKey = g.key;
    $('stockEditTitle').textContent = I18N.t('stock.modalTitle', { mat: g.material, thk: fmtNum(g.thicknessMm, 1) });
    var pSel = $('selStockPreset');
    pSel.innerHTML = '';
    (state.options.presets || []).forEach(function (pr, idx) {
      var opt = document.createElement('option');
      opt.value = String(idx);
      opt.textContent = pr.name;
      pSel.appendChild(opt);
    });
    var customOpt = document.createElement('option');
    customOpt.value = 'custom';
    customOpt.textContent = I18N.t('js.customPreset');
    pSel.appendChild(customOpt);
    var mIdx = (state.options.presets || []).findIndex(function (pr) {
      return Math.abs(pr.width - g.width) < 0.5 && Math.abs(pr.height - g.height) < 0.5;
    });
    pSel.value = mIdx >= 0 ? String(mIdx) : 'custom';

    $('inpStockW').value = String(Math.round(g.width));
    $('inpStockH').value = String(Math.round(g.height));
    $('inpStockGap').value = String(g.gap);
    $('inpStockMargin').value = String(g.margin);
    var b = $('btnStockAutoBadge');
    b.textContent = g.autoGapMargin ? I18N.t('left.autoGapOn') : I18N.t('left.autoGapManual');
    b.classList.toggle('is-manual', !g.autoGapMargin);
    document.querySelectorAll('#segStockAngle button').forEach(function (btn) {
      btn.classList.toggle('is-on', Number(btn.dataset.value) === g.rotationStep);
    });
    $('selStockCorner').value = g.corner || 'Auto';
    $('stockEditBackdrop').hidden = false;
  }

  function openUnresolvedModal(afterAct) {
    if (!state) return;
    pendingActionAfterResolve = typeof afterAct === 'string' ? afterAct : '';
    var unres = Array.isArray(state.unresolvedParts) ? state.unresolvedParts : [];
    if (unres.length === 0) return;
    var matOpts = (state.options && Array.isArray(state.options.materialOptions) && state.options.materialOptions.length > 0)
      ? state.options.materialOptions
      : ['Сталь', 'Оцинкованная сталь', 'Нержавеющая сталь', 'Алюминий', 'Латунь', 'Медь', 'Титан'];
    var bulkSel = $('selUnresBulkMat');
    bulkSel.innerHTML = matOpts.map(function (m) {
      return '<option value="' + escapeHtml(m) + '">' + escapeHtml(m) + '</option>';
    }).join('');
    if (state.options && state.options.defaultMaterial) bulkSel.value = state.options.defaultMaterial;

    $('unresolvedTableBody').innerHTML = unres.map(function (u) {
      var optsHtml = '<option value="">— ' + I18N.t('unres.choose') + ' —</option>' + matOpts.map(function (m) {
        return '<option value="' + escapeHtml(m) + '"' + (u.material === m ? ' selected' : '') + '>' + escapeHtml(m) + '</option>';
      }).join('');
      return '<tr data-unres-idx="' + u.index + '">' +
        '<td><div class="cn-unres-thumb"><svg viewBox="' + u.svgViewBox + '">' +
          (u.cutSvgPath ? '<path d="' + u.cutSvgPath + '" fill="none" stroke="var(--cu-ink)" stroke-width="1.6" vector-effect="non-scaling-stroke"/>' : '') +
        '</svg></div></td>' +
        '<td><b>' + escapeHtml(u.name) + '</b><div style="font-size:11px;color:var(--cu-ink-2)">' + fmtNum(u.width, 1) + ' × ' + fmtNum(u.height, 1) + ' · ' + u.qty + ' ' + I18N.t('unit.pcs') + '</div></td>' +
        '<td><div class="cu-select"><select data-unres-mat="' + u.index + '">' + optsHtml + '</select></div></td>' +
        '<td><div class="cu-field" style="width:92px"><input type="number" step="0.5" min="0" max="500" data-unres-thk="' + u.index + '" value="' + (u.thickness > 0 ? u.thickness : '') + '" placeholder="мм"></div></td>' +
        '<td data-unres-st="' + u.index + '"></td>' +
      '</tr>';
    }).join('');
    syncUnresolvedRows();
    $('unresolvedBackdrop').hidden = false;
  }

  function syncUnresolvedRows() {
    var allOk = true;
    document.querySelectorAll('#unresolvedTableBody tr').forEach(function (tr) {
      var mat = (tr.querySelector('[data-unres-mat]') || {}).value || '';
      var thk = parseFloat((tr.querySelector('[data-unres-thk]') || {}).value || '0') || 0;
      var ok = !!mat && thk > 0;
      if (!ok) allOk = false;
      var st = tr.querySelector('[data-unres-st]');
      if (st) st.innerHTML = ok
        ? '<span class="cn-unres-ok">✓ ' + I18N.t('unres.ready') + '</span>'
        : '<span class="cn-unres-req">⚠ ' + I18N.t('unres.required') + '</span>';
    });
    if ($('btnConfirmUnresolved')) $('btnConfirmUnresolved').disabled = !allOk;
  }

  if ($('tabLeftParts')) $('tabLeftParts').onclick = function () { switchLeftTab('parts'); };
  if ($('tabLeftStock')) $('tabLeftStock').onclick = function () { switchLeftTab('stock'); };
  if ($('btnToggleQuickOpts')) $('btnToggleQuickOpts').onclick = function () {
    var p = $('quickOptsPanel');
    if (!p) return;
    p.hidden = !p.hidden;
    if ($('quickOptsArrow')) $('quickOptsArrow').textContent = p.hidden ? '▾' : '▴';
  };
  if ($('btnOpenUnresolved')) $('btnOpenUnresolved').onclick = function () { openUnresolvedModal(''); };
  if ($('btnCloseUnresolved')) $('btnCloseUnresolved').onclick = function () { $('unresolvedBackdrop').hidden = true; pendingActionAfterResolve = ''; };
  if ($('btnCancelUnresolved')) $('btnCancelUnresolved').onclick = function () { $('unresolvedBackdrop').hidden = true; pendingActionAfterResolve = ''; };
  if ($('unresolvedTableBody')) {
    $('unresolvedTableBody').addEventListener('input', syncUnresolvedRows);
    $('unresolvedTableBody').addEventListener('change', syncUnresolvedRows);
  }
  if ($('btnUnresApplyAll')) $('btnUnresApplyAll').onclick = function () {
    var m = $('selUnresBulkMat').value;
    var t = $('inpUnresBulkThk').value;
    document.querySelectorAll('#unresolvedTableBody [data-unres-mat]').forEach(function (s) { s.value = m; });
    document.querySelectorAll('#unresolvedTableBody [data-unres-thk]').forEach(function (inp) { inp.value = t; });
    syncUnresolvedRows();
  };
  if ($('btnConfirmUnresolved')) $('btnConfirmUnresolved').onclick = function () {
    var items = [];
    document.querySelectorAll('#unresolvedTableBody tr').forEach(function (tr) {
      var idx = Number(tr.dataset.unresIdx);
      var mat = (tr.querySelector('[data-unres-mat]') || {}).value || '';
      var thk = parseFloat((tr.querySelector('[data-unres-thk]') || {}).value || '0') || 0;
      if (!isNaN(idx) && mat && thk > 0) items.push({ partIndex: idx, material: mat, thicknessMm: thk });
    });
    $('unresolvedBackdrop').hidden = true;
    var nextAct = pendingActionAfterResolve;
    pendingActionAfterResolve = '';
    if (items.length > 0) act('resolvePartsMetadata', { items: items });
    switchLeftTab('stock');
    if (nextAct) setTimeout(function () { act(nextAct); }, 80);
  };

  if ($('stockCardsList')) {
    $('stockCardsList').addEventListener('click', function (e) {
      var editBtn = e.target.closest('[data-edit-stock]');
      if (editBtn) { openStockEditModal(editBtn.dataset.editStock); return; }
      var card = e.target.closest('[data-stock-key]');
      if (card) { activeStockKey = card.dataset.stockKey; renderStockCards(); }
    });
    $('stockCardsList').addEventListener('dblclick', function (e) {
      var card = e.target.closest('[data-stock-key]');
      if (card) openStockEditModal(card.dataset.stockKey);
    });
  }
  if ($('partsList')) {
    $('partsList').addEventListener('click', function (e) {
      if (e.target.closest('[data-open-unres]')) { openUnresolvedModal(''); return; }
      var chip = e.target.closest('[data-jump-stock]');
      if (chip) {
        activeStockKey = chip.dataset.jumpStock;
        switchLeftTab('stock');
        renderStockCards();
      }
    });
  }
  if ($('selStockPreset')) $('selStockPreset').onchange = function () {
    if (this.value === 'custom' || !state) return;
    var pr = state.options.presets[Number(this.value)];
    if (!pr) return;
    $('inpStockW').value = String(Math.round(pr.width));
    $('inpStockH').value = String(Math.round(pr.height));
  };
  ['inpStockGap', 'inpStockMargin'].forEach(function (id) {
    if ($(id)) $(id).oninput = function () {
      var b = $('btnStockAutoBadge');
      if (b) { b.textContent = I18N.t('left.autoGapManual'); b.classList.add('is-manual'); }
    };
  });
  if ($('btnStockAutoBadge')) $('btnStockAutoBadge').onclick = function () {
    if (!state || !editingStockKey) return;
    var g = (state.stockGroups || []).find(function (x) { return x.key === editingStockKey; });
    var thk = g ? g.thicknessMm : 3;
    var rules = (state.options && Array.isArray(state.options.autoGapMarginRules)) ? state.options.autoGapMarginRules : [];
    var rec = { gap: 8, margin: 10 };
    for (var i = 0; i < rules.length; i++) {
      if (thk <= rules[i].maxThickness + 1e-6) { rec = rules[i]; break; }
    }
    $('inpStockGap').value = String(rec.gap);
    $('inpStockMargin').value = String(rec.margin);
    this.textContent = I18N.t('left.autoGapOn');
    this.classList.remove('is-manual');
  };
  document.querySelectorAll('#segStockAngle button').forEach(function (b) {
    b.onclick = function () {
      document.querySelectorAll('#segStockAngle button').forEach(function (x) { x.classList.remove('is-on'); });
      b.classList.add('is-on');
    };
  });
  if ($('btnCloseStockEdit')) $('btnCloseStockEdit').onclick = function () { $('stockEditBackdrop').hidden = true; };
  if ($('btnCancelStockEdit')) $('btnCancelStockEdit').onclick = function () { $('stockEditBackdrop').hidden = true; };
  if ($('btnSaveStockEdit')) $('btnSaveStockEdit').onclick = function () {
    if (!editingStockKey) return;
    var w = parseFloat($('inpStockW').value) || 3000;
    var h = parseFloat($('inpStockH').value) || 1500;
    var g = parseFloat($('inpStockGap').value);
    var m = parseFloat($('inpStockMargin').value);
    var angBtn = document.querySelector('#segStockAngle button.is-on');
    var rot = angBtn ? Number(angBtn.dataset.value) : 90;
    act('saveStockGroup', {
      key: editingStockKey,
      width: Math.max(100, Math.min(10000, w)),
      height: Math.max(100, Math.min(10000, h)),
      gap: isNaN(g) ? 8 : Math.max(0, Math.min(500, g)),
      margin: isNaN(m) ? 10 : Math.max(0, Math.min(500, m)),
      autoGapMargin: !$('btnStockAutoBadge').classList.contains('is-manual'),
      rotationStep: rot,
      corner: $('selStockCorner').value || 'Auto'
    });
    $('stockEditBackdrop').hidden = true;
  };
  Caramel.on('openUnresolvedModal', function () { openUnresolvedModal(''); });

  if ($('btnAutoGapBadge')) {
    $('btnAutoGapBadge').onclick = function () {
      if (state && state.options && state.options.autoGapMargin !== false && state.options.autoGapMarginManual) {
        act('applyAutoGapMargin');
      } else {
        openSettings('nest');
      }
    };
  }

  function toggleDropdown(btnId, menuId, usePortal) {
    var btn = $(btnId), menu = $(menuId);
    if (!btn || !menu) return;
    btn.onclick = function (e) {
      e.stopPropagation();
      var was = !menu.hidden;
      hideMenus();
      if (was) return;
      if (usePortal) showDropdownPortal(btn, menu);
      else menu.hidden = false;
    };
  }
  toggleDropdown('btnOpenDrop', 'openProjectMenu');
  toggleDropdown('btnExportGeo', 'exportGeoMenu', true);
  toggleDropdown('btnReportsMenu', 'reportsMenu', true);
  toggleDropdown('btnOsnapMenu', 'osnapPopover');
  if ($('osnapPopover')) {
    $('osnapPopover').addEventListener('click', function (e) { e.stopPropagation(); });
  }
  $('btnAlignDrop').onclick = function (e) { e.stopPropagation(); $('distMenu').hidden = true; $('transferMenu').hidden = true; var m = $('alignMenu'); m.hidden = !m.hidden; };
  $('btnDistDrop').onclick = function (e) { e.stopPropagation(); $('alignMenu').hidden = true; $('transferMenu').hidden = true; var m = $('distMenu'); m.hidden = !m.hidden; };
  $('btnTransferDrop').onclick = function (e) { e.stopPropagation(); $('alignMenu').hidden = true; $('distMenu').hidden = true; var m = $('transferMenu'); m.hidden = !m.hidden; };

  $('btnSettings').onclick = function () { openSettings('import'); };
  $('btnEditPresets').onclick = function () { openSettings('export'); };
  if ($('settingsTabs')) {
    $('settingsTabs').addEventListener('click', function (e) {
      var btn = e.target.closest('[data-set-tab]');
      if (btn) setSettingsTab(btn.dataset.setTab);
    });
  }
  if ($('btnAddFnTemplate')) {
    $('btnAddFnTemplate').onclick = function () {
      collectFnTemplatesFromDom();
      var val = blocksToTemplate(fnBuilderBlocks).trim();
      if (!val) return;
      if (fnBuilderEditIndex >= 0 && fnBuilderEditIndex < settingsDraft.fileNameTemplates.length) {
        settingsDraft.fileNameTemplates[fnBuilderEditIndex] = val;
        fnBuilderEditIndex = -1;
      } else {
        settingsDraft.fileNameTemplates.push(val);
      }
      renderFnTemplates();
      renderFnBuilder();
      runFnTemplateTest();
    };
  }
  if ($('btnClearFnBuilder')) {
    $('btnClearFnBuilder').onclick = function () {
      fnBuilderBlocks = [];
      fnBuilderEditIndex = -1;
      renderFnBuilder();
    };
  }
  if ($('btnAddFnCustomLit')) {
    $('btnAddFnCustomLit').onclick = function () {
      fnBuilderBlocks.push({ type: 'lit', value: 'текст' });
      renderFnBuilder();
    };
  }
  ['fnPalette', 'fnPaletteSep'].forEach(function (palId) {
    var pal = $(palId);
    if (!pal) return;
    pal.addEventListener('click', function (e) {
      var btn = e.target.closest('[data-btype]');
      if (!btn) return;
      fnBuilderBlocks.push({ type: btn.dataset.btype, value: btn.dataset.bval || '' });
      renderFnBuilder();
    });
    pal.addEventListener('dragstart', function (e) {
      var btn = e.target.closest('[data-btype]');
      if (!btn) return;
      fnDragPayload = { source: 'palette', type: btn.dataset.btype, value: btn.dataset.bval || '' };
      if (e.dataTransfer) {
        e.dataTransfer.effectAllowed = 'copy';
        e.dataTransfer.setData('text/plain', btn.dataset.bval || '');
      }
    });
  });
  if ($('fnBuilderCanvas')) {
    var cv = $('fnBuilderCanvas');
    cv.addEventListener('dragstart', function (e) {
      var node = e.target.closest('.cn-fn-node');
      if (!node) return;
      var idx = parseInt(node.dataset.bidx, 10);
      if (isNaN(idx)) return;
      fnDragPayload = { source: 'canvas', index: idx };
      node.classList.add('is-dragging');
      if (e.dataTransfer) {
        e.dataTransfer.effectAllowed = 'move';
        e.dataTransfer.setData('text/plain', String(idx));
      }
    });
    cv.addEventListener('dragend', function () {
      cv.querySelectorAll('.is-dragging,.is-drop-before').forEach(function (el) {
        el.classList.remove('is-dragging', 'is-drop-before');
      });
      cv.classList.remove('is-drag-over');
      fnDragPayload = null;
    });
    cv.addEventListener('dragover', function (e) {
      if (!fnDragPayload) return;
      e.preventDefault();
      cv.classList.add('is-drag-over');
      cv.querySelectorAll('.is-drop-before').forEach(function (el) { el.classList.remove('is-drop-before'); });
      var targetNode = e.target.closest('.cn-fn-node');
      if (targetNode) targetNode.classList.add('is-drop-before');
    });
    cv.addEventListener('dragleave', function (e) {
      if (!cv.contains(e.relatedTarget)) {
        cv.classList.remove('is-drag-over');
        cv.querySelectorAll('.is-drop-before').forEach(function (el) { el.classList.remove('is-drop-before'); });
      }
    });
    cv.addEventListener('drop', function (e) {
      e.preventDefault();
      cv.classList.remove('is-drag-over');
      cv.querySelectorAll('.is-drop-before').forEach(function (el) { el.classList.remove('is-drop-before'); });
      if (!fnDragPayload) return;
      var targetNode = e.target.closest('.cn-fn-node');
      var targetIdx = targetNode ? parseInt(targetNode.dataset.bidx, 10) : fnBuilderBlocks.length;
      if (isNaN(targetIdx)) targetIdx = fnBuilderBlocks.length;
      if (fnDragPayload.source === 'palette') {
        fnBuilderBlocks.splice(targetIdx, 0, { type: fnDragPayload.type, value: fnDragPayload.value });
      } else if (fnDragPayload.source === 'canvas') {
        var fromIdx = fnDragPayload.index;
        if (fromIdx >= 0 && fromIdx < fnBuilderBlocks.length && fromIdx !== targetIdx) {
          var moved = fnBuilderBlocks.splice(fromIdx, 1)[0];
          if (targetIdx > fromIdx) targetIdx--;
          fnBuilderBlocks.splice(targetIdx, 0, moved);
        }
      }
      fnDragPayload = null;
      renderFnBuilder();
    });
  }
  if ($('btnResetFnTemplates')) {
    $('btnResetFnTemplates').onclick = function () {
      var cat = getFnTemplateCatalog();
      settingsDraft.fileNameTemplates = cat.length > 0 ? cat.map(function (c) { return c.template; }) : DEFAULT_FN_TEMPLATES.slice();
      fnBuilderEditIndex = -1;
      renderFnTemplates();
      renderFnBuilder();
      runFnTemplateTest();
    };
  }
  if ($('btnReparseLoadedParts')) {
    $('btnReparseLoadedParts').onclick = function () {
      collectFnTemplatesFromDom();
      act('reparseFileNames', { templates: settingsDraft.fileNameTemplates || [] });
    };
  }
  if ($('fnTemplatesList')) {
    $('fnTemplatesList').addEventListener('click', function (e) {
      var editBtn = e.target.closest('[data-fn-edit]');
      if (editBtn) {
        collectFnTemplatesFromDom();
        var ei = parseInt(editBtn.dataset.fnEdit, 10);
        if (!isNaN(ei) && settingsDraft.fileNameTemplates[ei] != null) {
          fnBuilderEditIndex = ei;
          fnBuilderBlocks = parseTemplateToBlocks(settingsDraft.fileNameTemplates[ei]);
          renderFnBuilder();
        }
        return;
      }
      var tryBtn = e.target.closest('[data-fn-try]');
      if (tryBtn && $('inpFnTestSample')) {
        $('inpFnTestSample').value = tryBtn.dataset.fnTry || '';
        runFnTemplateTest();
        return;
      }
      var upBtn = e.target.closest('[data-fn-up]');
      if (upBtn) {
        collectFnTemplatesFromDom();
        var ui = parseInt(upBtn.dataset.fnUp, 10);
        if (!isNaN(ui) && ui > 0) {
          var tmpU = settingsDraft.fileNameTemplates[ui - 1];
          settingsDraft.fileNameTemplates[ui - 1] = settingsDraft.fileNameTemplates[ui];
          settingsDraft.fileNameTemplates[ui] = tmpU;
          renderFnTemplates();
          runFnTemplateTest();
        }
        return;
      }
      var dnBtn = e.target.closest('[data-fn-down]');
      if (dnBtn) {
        collectFnTemplatesFromDom();
        var di = parseInt(dnBtn.dataset.fnDown, 10);
        if (!isNaN(di) && di < settingsDraft.fileNameTemplates.length - 1) {
          var tmpD = settingsDraft.fileNameTemplates[di + 1];
          settingsDraft.fileNameTemplates[di + 1] = settingsDraft.fileNameTemplates[di];
          settingsDraft.fileNameTemplates[di] = tmpD;
          renderFnTemplates();
          runFnTemplateTest();
        }
        return;
      }
      var del = e.target.closest('[data-fn-del]');
      if (!del) return;
      collectFnTemplatesFromDom();
      var idx = parseInt(del.dataset.fnDel, 10);
      if (!isNaN(idx)) settingsDraft.fileNameTemplates.splice(idx, 1);
      renderFnTemplates();
      runFnTemplateTest();
    });
    $('fnTemplatesList').addEventListener('input', runFnTemplateTest);
  }
  if ($('inpFnTestSample')) $('inpFnTestSample').addEventListener('input', runFnTemplateTest);
  $('btnCloseSettings').onclick = function () { $('settingsBackdrop').hidden = true; };
  $('btnCancelSettings').onclick = function () { $('settingsBackdrop').hidden = true; };

  $('segThemeMode').addEventListener('cu:change', function (e) {
    settingsDraft.themeMode = e.detail.value;
    act('previewThemeMode', { themeMode: settingsDraft.themeMode });
  });

  if ($('segLangMode')) {
    $('segLangMode').addEventListener('cu:change', function (e) {
      var nextLang = (e.detail && e.detail.el && e.detail.el.dataset && e.detail.el.dataset.lang) || e.detail.value || 'auto';
      settingsDraft.language = nextLang;
      act('previewLang', { language: nextLang });
    });
  }

  if ($('segMcpClient')) {
    $('segMcpClient').addEventListener('click', function (e) {
      var btn = e.target.closest('button[data-value]');
      if (!btn) return;
      mcpClientFormat = btn.dataset.value || 'claude';
      renderMcpSettingsUi();
    });
  }
  if ($('btnCopyMcpPath')) {
    $('btnCopyMcpPath').onclick = function () {
      copyPlainText(($('inpMcpPath') && $('inpMcpPath').value) || '', 'js.mcpPathCopied');
    };
  }
  if ($('btnCopyMcpConfig')) {
    $('btnCopyMcpConfig').onclick = function () {
      copyPlainText(($('mcpConfigCode') && $('mcpConfigCode').textContent) || '', 'js.mcpConfigCopied');
    };
  }

  $('btnAddPreset').onclick = function () {
    var w = Caramel.parseNum($('inpPresetW').value);
    var h = Caramel.parseNum($('inpPresetH').value);
    if (!w || !h || w < 100 || h < 100 || w > 10000 || h > 10000) return;
    var u = I18N.t('unit.mm');
    var name = $('inpPresetName').value.trim() || (Math.round(h) + ' × ' + Math.round(w) + ' ' + u);
    settingsDraft.presets.push({ name: name, width: w, height: h });
    $('inpPresetName').value = '';
    renderSettingsPresets();
  };

  $('btnResetPresets').onclick = function () {
    var u = I18N.t('unit.mm');
    settingsDraft.presets = [
      { name: '1250 × 2500 ' + u, width: 2500, height: 1250 },
      { name: '1500 × 3000 ' + u, width: 3000, height: 1500 },
      { name: '1500 × 6000 ' + u, width: 6000, height: 1500 },
      { name: '2000 × 6000 ' + u, width: 6000, height: 2000 }
    ];
    renderSettingsPresets();
  };

  $('btnSaveSettings').onclick = function () {
    var stitch = Caramel.parseNum($('inpStitchTol').value);
    var dup = Caramel.parseNum($('inpDupTol').value);
    collectFnTemplatesFromDom();
    act('saveSettings', {
      themeMode: settingsDraft.themeMode,
      language: settingsDraft.language,
      autoParseFileNames: $('chkAutoParseNames') ? !!$('chkAutoParseNames').checked : true,
      fileNameTemplates: settingsDraft.fileNameTemplates || [],
      mergeAllLayers: $('chkMergeAllLayers') ? !!$('chkMergeAllLayers').checked : true,
      softDxfImport: $('chkSoftDxfImport') ? !!$('chkSoftDxfImport').checked : true,
      mergeOnImport: !!$('chkMergeImport').checked,
      colorByPart: !!$('chkColorByPartSet').checked,
      stitchTol: stitch === null ? 0.05 : Math.max(0, Math.min(0.5, stitch)),
      dupTol: dup === null ? 0.05 : Math.max(0, Math.min(2.0, dup)),
      cornerPreference: $('selDefaultCorner').value,
      lxdsRotateToPortrait: !!$('chkLxdsPortrait').checked,
      lxdsEngraveChannelPort: Number($('selLxdsEngraveChannel').value) || 2,
      pwj5OriginCorner: $('selPwj5Origin') ? (parseInt($('selPwj5Origin').value, 10) || 0) : 0,
      showRemnants: !!$('chkShowRemnants').checked,
      cutRemnants: !!$('chkCutRemnants').checked,
      minRemnantDim: (function () { var v = Caramel.parseNum($('inpMinRemnantDim').value); return v === null ? 100 : Math.max(10, Math.min(10000, v)); })(),
      showGrid: !!$('chkShowGrid').checked,
      gridMultiple: Math.max(1, Math.min(50, parseInt($('inpGridMultiple').value, 10) || 5)),
      snapToGrid: !!$('chkSnapToGrid').checked,
      snapToEdges: $('chkSnapToEdges') ? !!$('chkSnapToEdges').checked : true,
      autoGapMarginByThickness: $('chkAutoGapMargin') ? !!$('chkAutoGapMargin').checked : true,
      laserPowerKw: $('selSetLaserPower') ? (parseFloat($('selSetLaserPower').value) || 3) : 3,
      assistGas: $('selSetAssistGas') ? (parseInt($('selSetAssistGas').value, 10) || 0) : 0,
      dynamicsFactor: $('inpSetDynamicsFactor') ? Math.max(1, Math.min(3, parseFloat($('inpSetDynamicsFactor').value) || 1.2)) : 1.2,
      checkForUpdatesAutomatically: $('chkAutoUpdate') ? !!$('chkAutoUpdate').checked : true,
      mcpEnabled: $('chkMcpEnabled') ? !!$('chkMcpEnabled').checked : true,
      mcpAllowDirectControl: $('chkMcpDirect') ? !!$('chkMcpDirect').checked : false,
      presets: settingsDraft.presets
    });
    $('settingsBackdrop').hidden = true;
  };

  function closeLayers(applied) {
    if (!layerModalState) return;
    var reqId = layerModalState.requestId;
    var assign = {};
    layerModalState.layers.forEach(function (l) { assign[l.name] = l.operation; });
    act('layerModalResult', {
      requestId: reqId,
      applied: !!applied,
      applyForBatch: !!$('chkLayerBatch').checked,
      assignments: assign
    });
    if (!applied) {
      layerModalState = null;
      $('layersBackdrop').hidden = true;
    }
  }

  Caramel.on('layerModalAccepted', function () {
    layerModalState = null;
    $('layersBackdrop').hidden = true;
  });

  $('btnApplyLayers').onclick = function () { closeLayers(true); };
  $('btnCancelLayers').onclick = function () { closeLayers(false); };
  $('btnCloseLayers').onclick = function () { closeLayers(false); };

  $('btnConfirmOk').onclick = function () {
    $('confirmBackdrop').hidden = true;
    if (confirmCallback) { var cb = confirmCallback; confirmCallback = null; cb(); }
  };
  $('btnConfirmCancel').onclick = function () { $('confirmBackdrop').hidden = true; confirmCallback = null; };

  // Adaptive ribbon overflow: move whole command groups into a popup instead of clipping them.
  function setupRibbonOverflow() {
    var panes = Array.prototype.slice.call(document.querySelectorAll('.cn-rib-pane'));
    var hosts = [];
    panes.forEach(function (pane) {
      var originalNodes = Array.prototype.slice.call(pane.children).filter(function (el) {
        return el.classList.contains('cn-rib-grp') || el.classList.contains('cn-rib-sep');
      });
      var originalGroups = originalNodes.filter(function (el) {
        return el.classList.contains('cn-rib-grp');
      });
      pane.classList.add('cn-ribbon-adaptive');
      var host = document.createElement('div');
      host.className = 'cn-rib-overflow';
      host.hidden = true;
      var trigger = document.createElement('button');
      trigger.type = 'button';
      trigger.className = 'cn-rib-overflow-trigger';
      trigger.setAttribute('aria-haspopup', 'true');
      trigger.setAttribute('aria-expanded', 'false');
      trigger.textContent = (document.documentElement.lang || '').toLowerCase().indexOf('ru') === 0 ? String.fromCharCode(1045, 1097, 1105) : 'More';
      var icon = document.createElement('span');
      icon.className = 'cn-rib-overflow-chevron';
      icon.textContent = String.fromCharCode(9662);
      trigger.appendChild(icon);
      var panel = document.createElement('div');
      panel.className = 'cn-rib-overflow-panel';
      panel.hidden = true;
      // Portal the popup to body: ribbon/workspace stacking contexts must never clip it.
      document.body.appendChild(panel);
      host.appendChild(trigger);
      pane.appendChild(host);
      panel.addEventListener('click', function (ev) { ev.stopPropagation(); });
      trigger.addEventListener('click', function (ev) {
        ev.stopPropagation();
        var opening = panel.hidden;
        document.querySelectorAll('.cn-rib-overflow-panel').forEach(function (p) { p.hidden = true; });
        document.querySelectorAll('.cn-rib-overflow-trigger').forEach(function (b) { b.setAttribute('aria-expanded', 'false'); });
        panel.hidden = !opening;
        if (opening) positionOverflowPanel(trigger, panel);
        trigger.setAttribute('aria-expanded', opening ? 'true' : 'false');
      });
      hosts.push({ pane: pane, host: host, panel: panel, trigger: trigger, nodes: originalNodes, groups: originalGroups });
    });

    function positionOverflowPanel(trigger, panel) {
      var rect = trigger.getBoundingClientRect();
      var margin = 8;
      var maxWidth = Math.max(210, Math.min(460, window.innerWidth - margin * 2));
      panel.style.position = 'fixed';
      panel.style.zIndex = '99999';
      panel.style.right = 'auto';
      panel.style.width = 'auto';
      panel.style.maxWidth = maxWidth + 'px';
      var panelWidth = Math.min(Math.max(panel.offsetWidth, 210), maxWidth);
      panel.style.left = Math.max(margin, Math.min(rect.right - panelWidth, window.innerWidth - panelWidth - margin)) + 'px';
      var below = Math.max(0, window.innerHeight - rect.bottom - margin);
      var above = Math.max(0, rect.top - margin);
      var needed = Math.min(panel.scrollHeight || 240, 220);
      if (below >= needed || below >= above) {
        panel.style.top = (rect.bottom + 5) + 'px';
        panel.style.bottom = 'auto';
        panel.style.maxHeight = Math.max(120, below) + 'px';
      } else {
        panel.style.top = 'auto';
        panel.style.bottom = Math.max(margin, window.innerHeight - rect.top + 5) + 'px';
        panel.style.maxHeight = Math.max(120, above) + 'px';
      }
    }
    function syncSeparators(nodes, pane) {
      var firstVisible = -1, lastVisible = -1;
      for (var k = 0; k < nodes.length; k++) {
        if (nodes[k].classList.contains('cn-rib-grp') && nodes[k].parentElement === pane) {
          if (firstVisible === -1) firstVisible = k;
          lastVisible = k;
        }
      }
      for (var j = 0; j < nodes.length; j++) {
        if (nodes[j].classList.contains('cn-rib-sep')) {
          nodes[j].style.display = (firstVisible !== -1 && j > firstVisible && j < lastVisible) ? '' : 'none';
        }
      }
    }
    function relayout(item) {
      var pane = item.pane, panel = item.panel, host = item.host;
      var nodes = item.nodes, groups = item.groups;
      // Restore original DOM order (groups and separators); moving live nodes preserves handlers and command state.
      nodes.forEach(function (n) { pane.insertBefore(n, host); });
      syncSeparators(nodes, pane);
      panel.hidden = true;
      item.trigger.setAttribute('aria-expanded', 'false');
      host.hidden = true;
      if (!groups.length || pane.hidden || pane.getClientRects().length === 0) {
        return;
      }

      var paneRect = pane.getBoundingClientRect();
      function contentRight() {
        var right = host.hidden ? paneRect.left : host.getBoundingClientRect().right;
        groups.forEach(function (g) {
          if (g.parentElement === pane) right = Math.max(right, g.getBoundingClientRect().right);
        });
        return right;
      }
      // Check whether all groups fit cleanly without reserving the More button.
      if (contentRight() <= paneRect.right - 2) {
        return;
      }
      host.hidden = false;
      var collapsed = 0;
      // Actual rendered geometry includes labels, DPI scaling, separators and font changes.
      for (var i = groups.length - 1; i >= 0; i--) {
        if (contentRight() <= paneRect.right - 2) break;
        panel.insertBefore(groups[i], panel.firstChild);
        collapsed++;
        syncSeparators(nodes, pane);
      }
      if (collapsed) {
        host.hidden = false;
        panel.hidden = true;
      } else {
        host.hidden = true;
      }
    }

    var scheduled = false;
    function layoutAll() {
      scheduled = false;
      hosts.forEach(relayout);
    }
    function scheduleLayout() {
      if (scheduled) return;
      scheduled = true;
      requestAnimationFrame(layoutAll);
    }
    hosts.forEach(relayout);
    window.addEventListener('resize', function () {
      scheduleLayout();
      hosts.forEach(function (item) {
        if (!item.panel.hidden) positionOverflowPanel(item.trigger, item.panel);
      });
    }, { passive: true });
    document.querySelectorAll('.cn-rib-tab').forEach(function (tab) { tab.addEventListener('click', scheduleLayout); });
    if (typeof ResizeObserver !== 'undefined') {
      var observer = new ResizeObserver(scheduleLayout);
      var ribbon = document.getElementById('ribbonBody');
      if (ribbon) observer.observe(ribbon);
      hosts.forEach(function (item) { observer.observe(item.pane); });
    }
    document.addEventListener('click', function () {
      document.querySelectorAll('.cn-rib-overflow-panel').forEach(function (p) { p.hidden = true; });
      document.querySelectorAll('.cn-rib-overflow-trigger').forEach(function (b) { b.setAttribute('aria-expanded', 'false'); });
    });
    document.addEventListener('keydown', function (ev) {
      if (ev.key === 'Escape') {
        document.querySelectorAll('.cn-rib-overflow-panel').forEach(function (p) { p.hidden = true; });
        document.querySelectorAll('.cn-rib-overflow-trigger').forEach(function (b) { b.setAttribute('aria-expanded', 'false'); });
      }
    });
  }
  setupRibbonOverflow();
  // Ribbon tabs and sheet-graphics tools
  function setDrawTool(tool) {
    drawTool = tool || 'select';
    if (drawTool !== 'select' && freeRotate.active) exitFreeRotate();
    arcPoints = [];
    if (drawTool !== 'measure') measureState = { p1: null, p2: null, locked: false, circle: null, hoverCircle: null };
    if (drawTool !== 'contour') { selectedContours.clear(); hoveredContourKey = null; }
    cadHover = null;
    if (drawTool === 'select') activeSnap = null;
    document.querySelectorAll('[data-draw-tool]').forEach(function (b) { b.classList.toggle('is-on', b.dataset.drawTool === drawTool); });
    $('ribbonModePill').hidden = drawTool === 'select';
    var toolNames = {
      measure: I18N.t('js.toolMeasure'),
      microjoint: I18N.t('js.toolMicrojoint'),
      contour: I18N.t('js.toolContour'),
      line: I18N.t('js.toolLine'),
      rect: I18N.t('js.toolRect'),
      circle: I18N.t('js.toolCircle'),
      arc: I18N.t('js.toolArc'),
      text: I18N.t('js.toolText'),
      trim: I18N.t('js.toolTrim'),
      split: I18N.t('js.toolSplit'),
      extend: I18N.t('js.toolExtend')
    };
    $('ribbonModePill').textContent = drawTool === 'select' ? '' : I18N.t('js.modePrefix', { tool: toolNames[drawTool] || drawTool });
    canvas.style.cursor = 'crosshair';
    if (state) {
      renderSelectionBar();
      renderContourBar();
    }
    drawCanvas();
  }
  document.querySelectorAll('[data-rib-tab]').forEach(function (b) {
    b.addEventListener('click', function () {
      var tab=b.dataset.ribTab;
      if (tab === 'nest') setDrawTool('select');
      document.querySelectorAll('[data-rib-tab]').forEach(function (x) { x.classList.toggle('is-on',x===b); });
      $('ribPaneNest').hidden = tab !== 'nest';
      $('ribPaneDraw').hidden = tab !== 'draw';
      if ($('ribPaneCam')) $('ribPaneCam').hidden = tab !== 'cam';
      if ($('ribPaneOutput')) $('ribPaneOutput').hidden = tab !== 'output';
    });
  });
  $('btnToggleRibbon').onclick=function(){var collapsed=$('ribbonBody').hidden;$('ribbonBody').hidden=!collapsed;$('ribbonBar').classList.toggle('is-collapsed',!collapsed);};
  document.querySelectorAll('[data-draw-tool]').forEach(function(b){b.onclick=function(){setDrawTool(b.dataset.drawTool);};});
  document.querySelectorAll('[data-draw-layer]').forEach(function(b){b.onclick=function(){drawLayer=b.dataset.drawLayer;document.querySelectorAll('[data-draw-layer]').forEach(function(x){x.classList.toggle('is-on',x===b);});};});
  Caramel.on('graphicSelected',function(m){selectedGraphicId=m.id||null;selectedGraphicSheetIndex=state&&state.layout?state.layout.activeSheet:-1;var busy=!!(state&&state.busy),has=(state&&state.layout&&state.layout.selectedCount>0)||!!selectedGraphicId;$('btnOpenScaleDlg').disabled=busy||!has;$('btnExplodeTarget').disabled=busy||!has;drawCanvas();});
  Caramel.on('setDrawTool',function(m){setDrawTool(m&&m.tool?m.tool:'select');});

  function shapeModeChanged() {
    var mode=$('selShapeMode').value, target=$('selShapeTarget').value;
    if(target==='part' && mode!=='rect' && mode!=='disc'){ $('selShapeTarget').value='sheet'; target='sheet'; }
    var part=target==='part';
    $('shapeRectFields').hidden=mode==='disc'||mode==='text'; $('shapeDiscFields').hidden=mode!=='disc'; $('shapeTextFields').hidden=mode!=='text';
    $('wrapShapeH').hidden=mode==='line'; $('wrapShapeR').hidden=mode!=='rect'; $('wrapShapeAng').hidden=mode!=='line';
    $('shapePosRow').hidden=part; $('rowShapeLayer').hidden=part; $('shapePartMeta').hidden=!part;
  }
  function closeShapeDialog(){ $('shapeDialogBackdrop').hidden=true; }
  $('btnOpenShapeDialog').onclick=function(){shapeModeChanged();$('shapeDialogBackdrop').hidden=false;};
  $('btnCloseShapeDlg').onclick=closeShapeDialog; $('btnCancelShapeDlg').onclick=closeShapeDialog;
  $('selShapeMode').onchange=shapeModeChanged; $('selShapeTarget').onchange=shapeModeChanged;
  $('btnApplyShapeDlg').onclick=function(){
    var mode=$('selShapeMode').value, target=$('selShapeTarget').value;
    var n=function(id,def){var v=Caramel.parseNum($(id).value);return v===null?def:v;};
    act('createParametricShape',{mode:mode,target:target,layer:$('selShapeLayer').value,x:n('inpShapeX',20),y:n('inpShapeY',20),w:n('inpShapeW',200),h:mode==='text'?n('inpShapeTextH',12):n('inpShapeH',100),cornerRadius:n('inpShapeCorner',0),angle:mode==='text'?n('inpShapeTextAng',0):n('inpShapeAngle',0),outerD:n('inpShapeOuterD',120),innerD:n('inpShapeInnerD',0),text:mode==='text'?$('inpShapeText').value:'',name:$('inpShapePartName').value,qty:Math.max(1,Math.round(n('inpShapeQty',1)))});
    closeShapeDialog();
  };

  var arrayCircular=false, arrayUseGap=true;
  function openArrayDialog(circular){
    arrayCircular=!!circular; var g=!!selectedGraphicId && selectedGraphicSheetIndex===(state&&state.layout?state.layout.activeSheet:-1);
    $('arrayModalTitle').textContent = arrayCircular ? I18N.t('js.arrCircTitle') : I18N.t('js.arrRectTitle');
    $('arrayTargetSubtitle').textContent = g ? I18N.t('js.arrSubGraphic') : (state && state.layout && state.layout.selectedCount > 0 ? I18N.t('js.arrSubParts') : I18N.t('js.arrSubNone'));
    $('arrayRectBody').hidden=arrayCircular; $('arrayCircBody').hidden=!arrayCircular; $('arrayBackdrop').hidden=false;
  }
  $('btnOpenRectArray').onclick=function(){openArrayDialog(false);}; $('btnOpenCircArray').onclick=function(){openArrayDialog(true);};
  $('btnCloseArrayDlg').onclick=$('btnCancelArrayDlg').onclick=function(){$('arrayBackdrop').hidden=true;};
  document.querySelectorAll('[data-arr-gap]').forEach(function(b){b.onclick=function(){arrayUseGap=b.dataset.arrGap==='1';document.querySelectorAll('[data-arr-gap]').forEach(function(x){x.classList.toggle('is-on',x===b);});};});
  $('btnApplyArrayDlg').onclick=function(){
    var n=function(id,def){var v=Caramel.parseNum($(id).value);return v===null?def:v;};
    var isGraphic=!!selectedGraphicId && selectedGraphicSheetIndex===(state&&state.layout?state.layout.activeSheet:-1);
    act('createArray',{target:isGraphic?'graphic':'placement',graphicId:isGraphic?selectedGraphicId:'',circular:arrayCircular,cols:Math.max(1,Math.round(n('inpArrCols',3))),rows:Math.max(1,Math.round(n('inpArrRows',2))),stepX:n('inpArrStepX',10),stepY:n('inpArrStepY',10),useGap:arrayUseGap,cx:n('inpArrCx',500),cy:n('inpArrCy',500),count:Math.max(2,Math.round(n('inpArrCount',6))),totalAngleDeg:n('inpArrTotalAng',360),rotateItems:$('chkArrRotate').checked});
    $('arrayBackdrop').hidden=true;
  };
  $('btnDeleteGraphic').onclick=function(){if(selectedGraphicId){act('removeGraphic',{id:selectedGraphicId});selectedGraphicId=null;selectedGraphicSheetIndex=-1;drawCanvas();}};
  $('btnClearGraphics').onclick=function(){act('clearGraphics');selectedGraphicId=null;selectedGraphicSheetIndex=-1;};
  $('btnConvertToPart').onclick=function(){act('convertGraphicsToPart',selectedGraphicId?{graphicId:selectedGraphicId}:{});};
  $('btnExplodeTarget').onclick=function(){
    var g=!!selectedGraphicId && selectedGraphicSheetIndex===(state&&state.layout?state.layout.activeSheet:-1);
    act('explodeTarget', g ? { graphicId: selectedGraphicId } : {});
    if (g) { selectedGraphicId = null; selectedGraphicSheetIndex = -1; }
  };

  // Scale dialog
  var scaleUniform = true, scaleAnchor = 'center';
  function openScaleDialog() {
    if (!state) return;
    var g = !!selectedGraphicId && selectedGraphicSheetIndex === (state.layout ? state.layout.activeSheet : -1);
    if (!g && (!state.layout || state.layout.selectedCount <= 0)) {
      setStatus(I18N.t('js.scalePickPrompt'));
      return;
    }
    $('scaleTargetSubtitle').textContent = g ? I18N.t('js.scaleSubGraphic') : I18N.t('js.scaleSubPart');
    $('scaleBackdrop').hidden = false;
  }
  $('btnOpenScaleDlg').onclick = openScaleDialog;
  $('ribBtnScaleNest').onclick = openScaleDialog;
  $('btnCloseScaleDlg').onclick = $('btnCancelScaleDlg').onclick = function () { $('scaleBackdrop').hidden = true; };
  document.querySelectorAll('[data-scale-uniform]').forEach(function (b) {
    b.onclick = function () {
      scaleUniform = b.dataset.scaleUniform === '1';
      document.querySelectorAll('[data-scale-uniform]').forEach(function (x) { x.classList.toggle('is-on', x === b); });
      $('scaleUniformBody').hidden = !scaleUniform;
      $('scaleAxisBody').hidden = scaleUniform;
    };
  });
  document.querySelectorAll('[data-scale-anchor]').forEach(function (b) {
    b.onclick = function () {
      scaleAnchor = b.dataset.scaleAnchor;
      document.querySelectorAll('[data-scale-anchor]').forEach(function (x) { x.classList.toggle('is-on', x === b); });
    };
  });
  document.querySelectorAll('[data-scale-preset]').forEach(function (b) {
    b.onclick = function () { $('inpScaleFactor').value = fmtNum(Number(b.dataset.scalePreset), 3); };
  });
  $('btnApplyScaleDlg').onclick = function () {
    var n = function (id, def) { var v = Caramel.parseNum($(id).value); return v === null ? def : v; };
    var sx = scaleUniform ? Math.max(0.01, n('inpScaleFactor', 1)) : Math.max(0.01, n('inpScaleX', 1));
    var sy = scaleUniform ? sx : Math.max(0.01, n('inpScaleY', 1));
    var g = !!selectedGraphicId && selectedGraphicSheetIndex === (state && state.layout ? state.layout.activeSheet : -1);
    var payload = { graphicId: g ? selectedGraphicId : '', scaleX: sx, scaleY: sy };
    if (scaleAnchor === 'origin') { payload.baseX = 0; payload.baseY = 0; }
    act('scaleTarget', payload);
    $('scaleBackdrop').hidden = true;
  };

  // Drag-and-drop from partsList to canvas
  $('partsList').addEventListener('mousedown', function (e) {
    if (e.button !== 0 || !state || state.busy) return;
    if (e.target.closest('input,label,button')) return;
    var item = e.target.closest('.cn-part-item');
    if (!item) return;
    var idx = Number(item.dataset.partIdx);
    var partObj = state.parts.find(function (p) { return p.index === idx; });
    if (!partObj) return;
    var pCut = null, pEng = null;
    try { if (partObj.cutSvgPath) pCut = new Path2D(partObj.cutSvgPath); } catch (_) { }
    try { if (partObj.engSvgPath) pEng = new Path2D(partObj.engSvgPath); } catch (_) { }
    partDrag = {
      active: false,
      partIndex: idx,
      part: partObj,
      pathCut: pCut,
      pathEng: pEng,
      elem: item,
      startX: e.clientX,
      startY: e.clientY,
      clientX: e.clientX,
      clientY: e.clientY,
      overCanvas: false,
      wx: 0,
      wy: 0
    };
  });

  // Snap toggles
  function syncSnapUi() {
    $('btnSnapMaster').classList.toggle('is-on', snapState.master);
    $('snapToggleBar').classList.toggle('is-muted', !snapState.master);
    document.querySelectorAll('[data-snap]').forEach(function (b) {
      var enabled = !!snapState[b.dataset.snap];
      if (b.dataset.snap === 'edge' && state && state.options && state.options.snapToEdges === false) enabled = false;
      b.classList.toggle('is-on', enabled);
    });
  }
  function updateGridStepHint() {
    var l = state ? state.layout : null;
    var baseStep = (l && l.sheetGap > 0) ? l.sheetGap : 8;
    var mult = Math.max(1, Math.min(50, parseInt($('inpGridMultiple').value, 10) || 5));
    var hintEl = $('gridStepHint');
    if (hintEl) hintEl.textContent = I18N.t('js.gridHint', { mult: mult, base: fmtNum(baseStep, 1), step: fmtNum(mult * baseStep, 1) });
  }
  if ($('inpGridMultiple')) $('inpGridMultiple').oninput = updateGridStepHint;
  if ($('btnGridToggle')) {
    $('btnGridToggle').onclick = function () {
      var curOn = !(state && state.options && state.options.showGrid === false);
      act('toggleGrid', { showGrid: !curOn });
    };
  }
  if ($('btnSnapGrid')) {
    $('btnSnapGrid').onclick = function () {
      var showOn = !(state && state.options && state.options.showGrid === false);
      var snapOn = !(state && state.options && state.options.snapToGrid === false);
      act('toggleGrid', { showGrid: showOn, snapToGrid: !snapOn });
    };
  }

  // Laser CAM Ribbon & Dialog bindings
  if ($('ribBtnSortSmart')) $('ribBtnSortSmart').onclick = function () { act('sortCutOrder', { mode: 'SmartNestedFirst' }); };
  if ($('ribBtnSortSnakeX')) $('ribBtnSortSnakeX').onclick = function () { act('sortCutOrder', { mode: 'SnakeX' }); };
  if ($('ribBtnSortSnakeY')) $('ribBtnSortSnakeY').onclick = function () { act('sortCutOrder', { mode: 'SnakeY' }); };
  if ($('ribBtnCutFirst')) $('ribBtnCutFirst').onclick = function () { act('moveCutOrder', { toFirst: true }); };
  if ($('ribBtnShowCamOverlay')) $('ribBtnShowCamOverlay').onclick = function () {
    var wasOn = !!(state && state.options && state.options.cam && state.options.cam.showOverlay);
    if (wasOn && drawTool === 'microjoint') setDrawTool('select');
    act('toggleCamFlag', { flag: 'overlay' });
  };
  if ($('ribBtnSimulate')) $('ribBtnSimulate').onclick = function () {
    if (simState.active) stopSim();
    else startSim();
  };
  if ($('ribBtnSimQuick')) $('ribBtnSimQuick').onclick = function () {
    if (simState.active) stopSim();
    else startSim();
  };

  function buildSimTimeline() {
    simState.steps = [];
    simState.totalSec = 0;
    if (!state || !state.camPreview || !Array.isArray(state.camPreview.paths)) return;
    var cutSpdMmSec = Math.max(50, simState.cutSpeedMmPerMin) / 60.0;
    var engSpdMmSec = Math.max(50, (state.options && state.options.production && state.options.production.engraveSpeedMmPerMin) || simState.cutSpeedMmPerMin * 1.5) / 60.0;
    var rapidMmSec = Math.max(1000, simState.rapidSpeedMmPerMin) / 60.0;
    var pierceSec = Math.max(0, Math.min(2.0, (state.options && state.options.production && state.options.production.pierceSeconds) || 0.25));

    var t = 0, hx = 0, hy = 0;
    function pushSeg(type, x0, y0, x1, y1, spd, label) {
      var len = Math.hypot(x1 - x0, y1 - y0);
      if (len < 1e-4) return;
      var dur = len / spd;
      simState.steps.push({ type: type, x0: x0, y0: y0, x1: x1, y1: y1, t0: t, t1: t + dur, label: label || '' });
      t += dur;
    }

    var paths = state.camPreview.paths;
    for (var i = 0; i < paths.length; i++) {
      var p = paths[i];
      if (!p.pts || p.pts.length < 4) continue;
      var sx = p.lead ? p.lead.px : p.pts[0];
      var sy = p.lead ? p.lead.py : p.pts[1];
      pushSeg('rapid', hx, hy, sx, sy, rapidMmSec, p.block || '');
      if (p.lead) {
        if (pierceSec > 0.01) {
          simState.steps.push({ type: 'pierce', x0: sx, y0: sy, x1: sx, y1: sy, t0: t, t1: t + pierceSec, label: p.block || '' });
          t += pierceSec;
        }
        pushSeg('lead', p.lead.px, p.lead.py, p.lead.ex, p.lead.ey, cutSpdMmSec, p.block || '');
      }
      var segType = p.kind === 'engrave' ? 'engrave' : 'cut';
      var segSpd = p.kind === 'engrave' ? engSpdMmSec : cutSpdMmSec;
      for (var k = 0; k + 3 < p.pts.length; k += 2) {
        pushSeg(segType, p.pts[k], p.pts[k + 1], p.pts[k + 2], p.pts[k + 3], segSpd, p.block || '');
      }
      hx = p.pts[p.pts.length - 2];
      hy = p.pts[p.pts.length - 1];
    }
    pushSeg('rapid', hx, hy, 0, 0, rapidMmSec, '');
    simState.totalSec = t;
    if (simState.timeSec > simState.totalSec) simState.timeSec = simState.totalSec;
  }

  function fmtSimTime(sec) {
    sec = Math.max(0, Math.floor(sec));
    var m = Math.floor(sec / 60), s = sec % 60;
    return (m < 10 ? '0' : '') + m + ':' + (s < 10 ? '0' : '') + s;
  }

  function updateSimUi() {
    var bar = $('simBar');
    if (!bar) return;
    bar.hidden = !simState.active;
    if (!simState.active) return;
    if ($('btnSimPlay')) $('btnSimPlay').textContent = simState.playing ? '⏸' : '▶';
    if ($('simSlider')) {
      var frac = simState.totalSec > 0 ? Math.round((simState.timeSec / simState.totalSec) * 1000) : 0;
      $('simSlider').value = String(frac);
    }
    if ($('simTimeText')) $('simTimeText').textContent = fmtSimTime(simState.timeSec) + ' / ' + fmtSimTime(simState.totalSec);
    if ($('ribBtnSimulate')) $('ribBtnSimulate').classList.toggle('is-on', true);
    var curOp = I18N.t('js.simOpReady');
    // Timeline steps are ordered by time. Binary search avoids scanning every
    // segment on every animation frame just to update the status label.
    var lo = 0, hi = simState.steps.length - 1, active = -1;
    while (lo <= hi) {
      var mid = (lo + hi) >> 1;
      if (simState.steps[mid].t1 < simState.timeSec) lo = mid + 1;
      else { active = mid; hi = mid - 1; }
    }
    if (active >= 0) {
      var st = simState.steps[active];
      if (simState.timeSec >= st.t0) {
        curOp = st.type === 'rapid' ? I18N.t('js.simOpRapid')
          : (st.type === 'pierce' ? I18N.t('js.simOpPierce')
          : (st.type === 'engrave' ? I18N.t('js.simOpEngrave')
          : (st.type === 'lead' ? I18N.t('js.simOpLead') : I18N.t('js.simOpCut'))));
        if (st.label) curOp += ' · ' + st.label;
      }
    }
    if ($('simStatusPill')) $('simStatusPill').textContent = curOp;
  }

  function drawSimOverlay(ctx, m, sh) {
    if (!simState.steps || simState.steps.length === 0) return;
    var t = simState.timeSec;
    var hx = 0, hy = 0, activeType = 'rapid';

    ctx.save();
    ctx.lineCap = 'round';
    ctx.lineJoin = 'round';
    ctx.lineWidth = 2.6 / m.scale;

    // Batch the travelled toolpath by operation type. The previous renderer
    // issued beginPath()+stroke() for every single segment on every frame;
    // with hundreds of parts this produced thousands of synchronous canvas
    // strokes per frame and could make the WebView2 renderer appear frozen.
    var cutPath = new Path2D(), leadPath = new Path2D(), engravePath = new Path2D();
    var hasCut = false, hasLead = false, hasEngrave = false;
    for (var i = 0; i < simState.steps.length; i++) {
      var st = simState.steps[i];
      if (st.t0 > t) break;
      var frac = st.t1 > st.t0 ? Math.min(1, (t - st.t0) / (st.t1 - st.t0)) : 1;
      var ex = st.x0 + (st.x1 - st.x0) * frac;
      var ey = st.y0 + (st.y1 - st.y0) * frac;
      if (st.type === 'cut' || st.type === 'lead' || st.type === 'engrave') {
        var path = st.type === 'cut' ? cutPath : (st.type === 'lead' ? leadPath : engravePath);
        path.moveTo(st.x0, sh - st.y0);
        path.lineTo(ex, sh - ey);
        if (st.type === 'cut') hasCut = true;
        else if (st.type === 'lead') hasLead = true;
        else hasEngrave = true;
      }
      hx = ex; hy = ey; activeType = st.type;
    }
    if (hasCut) { ctx.strokeStyle = '#2F9E44'; ctx.stroke(cutPath); }
    if (hasLead) { ctx.strokeStyle = '#F59F00'; ctx.stroke(leadPath); }
    if (hasEngrave) { ctx.strokeStyle = '#AE3EC9'; ctx.stroke(engravePath); }

    // Draw Laser Head Marker
    var sy = sh - hy;
    var hr = 9 / m.scale;
    var isFiring = activeType === 'cut' || activeType === 'lead' || activeType === 'engrave' || activeType === 'pierce';
    ctx.strokeStyle = isFiring ? '#E03131' : '#1864AB';
    ctx.lineWidth = 1.8 / m.scale;
    ctx.beginPath();
    ctx.arc(hx, sy, hr, 0, Math.PI * 2);
    ctx.stroke();
    ctx.beginPath();
    ctx.moveTo(hx - hr * 1.4, sy); ctx.lineTo(hx + hr * 1.4, sy);
    ctx.moveTo(hx, sy - hr * 1.4); ctx.lineTo(hx, sy + hr * 1.4);
    ctx.stroke();
    if (isFiring) {
      ctx.fillStyle = 'rgba(255, 146, 43, 0.85)';
      ctx.beginPath();
      ctx.arc(hx, sy, 3.6 / m.scale, 0, Math.PI * 2);
      ctx.fill();
    }
    ctx.restore();
  }

  function stepSim(ts) {
    if (!simState.active || !simState.playing) return;
    if (!simState.lastTs) simState.lastTs = ts;
    var dt = Math.min(0.1, (ts - simState.lastTs) / 1000.0);
    simState.lastTs = ts;
    simState.timeSec += dt * simState.mul;
    if (simState.timeSec >= simState.totalSec) {
      simState.timeSec = simState.totalSec;
      simState.playing = false;
    }
    updateSimUi();
    drawCanvas();
    if (simState.playing) simState.rafId = requestAnimationFrame(stepSim);
  }

  function startSim() {
    if (!state || !state.camPreview || !state.camPreview.paths || state.camPreview.paths.length === 0) {
      setStatus(I18N.t('js.simNoPath'));
      return;
    }
    simState.active = true;
    buildSimTimeline();
    simState.timeSec = 0;
    simState.playing = true;
    simState.lastTs = 0;
    updateSimUi();
    drawCanvas();
    if (simState.rafId) cancelAnimationFrame(simState.rafId);
    simState.rafId = requestAnimationFrame(stepSim);
  }

  function stopSim(skipDraw) {
    simState.active = false;
    simState.playing = false;
    simState.timeSec = 0;
    if (simState.rafId) { cancelAnimationFrame(simState.rafId); simState.rafId = 0; }
    if ($('simBar')) $('simBar').hidden = true;
    if ($('ribBtnSimulate')) $('ribBtnSimulate').classList.remove('is-on');
    if (skipDraw !== true) drawCanvas();
  }

  if ($('btnSimPlay')) $('btnSimPlay').onclick = function () {
    if (!simState.active) return;
    if (simState.playing) {
      simState.playing = false;
      if (simState.rafId) { cancelAnimationFrame(simState.rafId); simState.rafId = 0; }
    } else {
      if (simState.timeSec >= simState.totalSec) simState.timeSec = 0;
      simState.playing = true;
      simState.lastTs = 0;
      simState.rafId = requestAnimationFrame(stepSim);
    }
    updateSimUi();
  };
  if ($('btnSimStop')) $('btnSimStop').onclick = function () { stopSim(); };
  if ($('simSlider')) $('simSlider').oninput = function () {
    if (!simState.active) return;
    var frac = Number($('simSlider').value || 0) / 1000.0;
    simState.timeSec = simState.totalSec * frac;
    updateSimUi();
    drawCanvas();
  };
  if ($('inpSimSpeed')) $('inpSimSpeed').onchange = function () {
    var v = Math.max(100, Math.min(60000, Number($('inpSimSpeed').value || 4000)));
    simState.cutSpeedMmPerMin = v;
    if (simState.active) {
      var frac = simState.totalSec > 0 ? simState.timeSec / simState.totalSec : 0;
      buildSimTimeline();
      simState.timeSec = simState.totalSec * frac;
      updateSimUi();
      drawCanvas();
    }
  };
  document.querySelectorAll('[data-sim-mul]').forEach(function (btn) {
    btn.onclick = function () {
      simState.mul = Number(btn.dataset.simMul || 1);
      document.querySelectorAll('[data-sim-mul]').forEach(function (b) { b.classList.toggle('is-on', b === btn); });
    };
  });
  if ($('ribBtnToggleLead')) $('ribBtnToggleLead').onclick = function () { act('toggleCamFlag', { flag: 'lead' }); };
  if ($('ribBtnToggleKerf')) $('ribBtnToggleKerf').onclick = function () { act('toggleCamFlag', { flag: 'kerf' }); };
  if ($('ribBtnToggleMj')) $('ribBtnToggleMj').onclick = function () { act('toggleCamFlag', { flag: 'microjoint' }); };
  if ($('btnContourOuter')) $('btnContourOuter').onclick = function () { applySelectedContoursType('outer'); };
  if ($('btnContourInner')) $('btnContourInner').onclick = function () { applySelectedContoursType('inner'); };
  if ($('btnContourFlip')) $('btnContourFlip').onclick = function () { applySelectedContoursType('flip'); };
  if ($('btnContourReset')) $('btnContourReset').onclick = function () { applySelectedContoursType('reset'); };
  if ($('btnContourExit')) $('btnContourExit').onclick = function () { setDrawTool('select'); };
  if ($('ribBtnShowRemnants')) $('ribBtnShowRemnants').onclick = function () { act('toggleRemnantsFlag', { flag: 'show' }); };
  if ($('ribBtnExportRemnants')) $('ribBtnExportRemnants').onclick = function () { act('toggleRemnantsFlag', { flag: 'export' }); };

  function openCamDialog() {
    if (!state || !state.options || !state.options.cam) return;
    var c = state.options.cam;
    $('chkCamKerf').checked = !!c.enableKerf;
    $('inpCamOuterKerf').value = fmtNum(c.outerKerfMm != null ? c.outerKerfMm : 0.2, 2);
    $('inpCamInnerKerf').value = fmtNum(c.innerKerfMm != null ? c.innerKerfMm : 0.15, 2);
    $('chkCamLead').checked = !!c.enableLead;
    $('selCamLeadStyle').value = c.leadStyle || 'LineAndArc';
    $('inpCamLeadLen').value = fmtNum(c.leadLengthMm != null ? c.leadLengthMm : 3.0, 2);
    $('inpCamLeadAng').value = fmtNum(c.leadAngleDeg != null ? c.leadAngleDeg : 90, 0);
    $('inpCamLeadArcR').value = fmtNum(c.leadArcRadiusMm != null ? c.leadArcRadiusMm : 1.0, 2);
    $('inpCamLeadOut').value = fmtNum(c.leadOutLengthMm != null ? c.leadOutLengthMm : 0.0, 2);
    $('chkCamMj').checked = !!c.enableMicrojoints;
    $('inpCamMjSize').value = fmtNum(c.microjointSizeMm != null ? c.microjointSizeMm : 2.0, 2);
    $('inpCamMjCount').value = String(c.microjointsPerContour != null ? c.microjointsPerContour : 1);
    $('inpCamMjSpacing').value = fmtNum(c.microjointSpacingMm != null ? c.microjointSpacingMm : 0, 0);
    $('inpCamMjMaxPart').value = fmtNum(c.microjointMaxPartSizeMm != null ? c.microjointMaxPartSizeMm : 0, 0);
    $('chkCamMjLeadIn').checked = c.microjointLeadIn !== false;
    $('chkCamExportBlocks').checked = c.exportBlocks !== false;
    $('chkCamShowOverlay').checked = !!c.showOverlay;
    Caramel.refresh();
    $('camBackdrop').hidden = false;
  }
  function closeCamDialog() { $('camBackdrop').hidden = true; }
  if ($('ribBtnCamDialog')) $('ribBtnCamDialog').onclick = openCamDialog;
  if ($('btnCloseCamDlg')) $('btnCloseCamDlg').onclick = closeCamDialog;
  if ($('btnCancelCamDlg')) $('btnCancelCamDlg').onclick = closeCamDialog;
  if ($('btnApplyCamDlg')) {
    $('btnApplyCamDlg').onclick = function () {
      var n = function (id, def) { var v = Caramel.parseNum($(id).value); return v === null ? def : v; };
      act('saveCamSettings', {
        enableKerf: !!$('chkCamKerf').checked,
        outerKerfMm: n('inpCamOuterKerf', 0.2),
        innerKerfMm: n('inpCamInnerKerf', 0.15),
        enableLead: !!$('chkCamLead').checked,
        leadStyle: $('selCamLeadStyle').value,
        leadLengthMm: n('inpCamLeadLen', 3.0),
        leadAngleDeg: n('inpCamLeadAng', 90.0),
        leadArcRadiusMm: n('inpCamLeadArcR', 1.0),
        leadOutLengthMm: n('inpCamLeadOut', 0.0),
        enableMicrojoints: !!$('chkCamMj').checked,
        microjointSizeMm: n('inpCamMjSize', 2.0),
        microjointsPerContour: Math.max(1, Math.round(n('inpCamMjCount', 1))),
        microjointSpacingMm: n('inpCamMjSpacing', 0),
        microjointMaxPartSizeMm: n('inpCamMjMaxPart', 0),
        microjointLeadIn: !!$('chkCamMjLeadIn').checked,
        exportBlocks: !!$('chkCamExportBlocks').checked,
        showOverlay: !!$('chkCamShowOverlay').checked
      });
      closeCamDialog();
    };
  }
  $('btnSnapMaster').onclick = function () { snapState.master = !snapState.master; if (!snapState.master) activeSnap = null; syncSnapUi(); drawCanvas(); };
  document.querySelectorAll('[data-snap]').forEach(function (b) {
    b.onclick = function () { snapState[b.dataset.snap] = !snapState[b.dataset.snap]; syncSnapUi(); drawCanvas(); };
  });

  // Custom fast hover tooltip
  var tipTimer = null, tipTarget = null;
  function hideTooltip() {
    if (tipTimer) { clearTimeout(tipTimer); tipTimer = null; }
    tipTarget = null;
    $('cnTooltip').hidden = true;
  }
  function showTooltipFor(el) {
    var title = el.dataset.tipTitle || '';
    if (!title) return;
    $('cnTooltipTitle').textContent = title;
    $('cnTooltipDesc').textContent = el.dataset.tipDesc || '';
    $('cnTooltipDesc').hidden = !el.dataset.tipDesc;
    if (el.dataset.tipKey) {
      $('cnTooltipKey').textContent = el.dataset.tipKey;
      $('cnTooltipKey').hidden = false;
    } else {
      $('cnTooltipKey').hidden = true;
    }
    var tip = $('cnTooltip');
    tip.hidden = false;
    var r = el.getBoundingClientRect();
    var tw = tip.offsetWidth, th = tip.offsetHeight;
    var left = Math.max(8, Math.min(window.innerWidth - tw - 8, r.left + (r.width - tw) * 0.5));
    var top = r.bottom + 8;
    if (top + th > window.innerHeight - 8) top = Math.max(8, r.top - th - 8);
    tip.style.left = Math.round(left) + 'px';
    tip.style.top = Math.round(top) + 'px';
  }
  document.addEventListener('mouseover', function (e) {
    var el = e.target.closest('[data-tip-title]');
    if (!el) return;
    if (el === tipTarget) return;
    hideTooltip();
    tipTarget = el;
    tipTimer = setTimeout(function () { if (tipTarget === el) showTooltipFor(el); }, 200);
  });
  document.addEventListener('mouseout', function (e) {
    if (!tipTarget) return;
    var rel = e.relatedTarget;
    if (!rel || !tipTarget.contains(rel)) hideTooltip();
  });
  document.addEventListener('mousedown', hideTooltip);

  function closeQuickText(){ $('textPromptBackdrop').hidden=true; pendingTextPoint=null; }
  $('btnCloseTextDlg').onclick=$('btnCancelTextDlg').onclick=closeQuickText;
  $('btnApplyTextDlg').onclick=function(){ if(!pendingTextPoint){closeQuickText();return;} var h=Caramel.parseNum($('inpQuickTextH').value), a=Caramel.parseNum($('inpQuickTextAng').value); act('addGraphic',{kind:'Text',layer:drawLayer,x1:pendingTextPoint.x,y1:pendingTextPoint.y,x2:h===null?12:h,y2:a===null?0:a,text:$('inpQuickText').value}); closeQuickText(); };
  // Portrait workspace drawers. The desktop three-column layout remains unchanged.
  (function setupPortraitDrawers() {
    var workspace = $('workspace');
    var backdrop = $('drawerBackdrop');
    var partsButton = $('btnPortraitParts');
    var sheetsButton = $('btnPortraitSheets');
    if (!workspace || !backdrop || !partsButton || !sheetsButton) return;

    function closeDrawers() {
      workspace.classList.remove('is-left-open', 'is-right-open');
      partsButton.setAttribute('aria-expanded', 'false');
      sheetsButton.setAttribute('aria-expanded', 'false');
    }
    function openDrawer(side) {
      var left = side === 'left';
      workspace.classList.toggle('is-left-open', left);
      workspace.classList.toggle('is-right-open', !left);
      partsButton.setAttribute('aria-expanded', left ? 'true' : 'false');
      sheetsButton.setAttribute('aria-expanded', left ? 'false' : 'true');
    }
    partsButton.addEventListener('click', function () {
      if (workspace.classList.contains('is-left-open')) closeDrawers();
      else openDrawer('left');
    });
    sheetsButton.addEventListener('click', function () {
      if (workspace.classList.contains('is-right-open')) closeDrawers();
      else openDrawer('right');
    });
    backdrop.addEventListener('click', closeDrawers);
    window.addEventListener('keydown', function (e) {
      if (e.key === 'Escape' && (workspace.classList.contains('is-left-open') || workspace.classList.contains('is-right-open'))) {
        closeDrawers();
        e.stopPropagation();
      }
    }, true);
    var portraitQuery = window.matchMedia ? window.matchMedia('(orientation: portrait), (max-width: 1100px)') : null;
    if (portraitQuery) {
      var onOrientationChange = function (e) { if (!e.matches) closeDrawers(); };
      if (portraitQuery.addEventListener) portraitQuery.addEventListener('change', onOrientationChange);
      else if (portraitQuery.addListener) portraitQuery.addListener(onOrientationChange);
    }
  })();

  // Splitter dragging + double-click reset
  var splitter = $('leftSplitter');
  var splitDrag = null;
  splitter.addEventListener('mousedown', function (e) {
    splitDrag = { startX: e.clientX, startW: $('leftPanel').getBoundingClientRect().width };
    splitter.classList.add('is-dragging');
    e.preventDefault();
  });
  window.addEventListener('mousemove', function (e) {
    if (!splitDrag) return;
    var w = Math.max(310, Math.min(620, Math.round(splitDrag.startW + (e.clientX - splitDrag.startX))));
    document.documentElement.style.setProperty('--left-w', w + 'px');
    drawCanvas();
  });
  window.addEventListener('mouseup', function () {
    if (!splitDrag) return;
    splitter.classList.remove('is-dragging');
    var w = Math.round($('leftPanel').getBoundingClientRect().width);
    splitDrag = null;
    act('setLeftWidth', { width: w });
  });
  splitter.addEventListener('dblclick', function () {
    document.documentElement.style.setProperty('--left-w', '376px');
    drawCanvas();
    act('setLeftWidth', { width: 376 });
  });

  if ($('selDefaultMaterial')) {
    $('selDefaultMaterial').onchange = function () {
      act('setDefaultMaterial', { material: $('selDefaultMaterial').value });
    };
  }

  var rightSplitter = $('rightSplitter');
  var rightSplitDrag = null;
  if (rightSplitter) {
    rightSplitter.addEventListener('mousedown', function (e) {
      rightSplitDrag = { startX: e.clientX, startW: $('rightPanel').getBoundingClientRect().width };
      rightSplitter.classList.add('is-dragging');
      e.preventDefault();
    });
    window.addEventListener('mousemove', function (e) {
      if (!rightSplitDrag) return;
      var w = Math.max(170, Math.min(420, Math.round(rightSplitDrag.startW - (e.clientX - rightSplitDrag.startX))));
      document.documentElement.style.setProperty('--right-w', w + 'px');
      drawCanvas();
    });
    window.addEventListener('mouseup', function () {
      if (!rightSplitDrag) return;
      rightSplitter.classList.remove('is-dragging');
      var w = Math.round($('rightPanel').getBoundingClientRect().width);
      rightSplitDrag = null;
      act('setRightWidth', { width: w });
    });
    rightSplitter.addEventListener('dblclick', function () {
      document.documentElement.style.setProperty('--right-w', '210px');
      drawCanvas();
      act('setRightWidth', { width: 210 });
    });
  }

  // Keyboard shortcuts
  window.addEventListener('keydown', function (e) {
    if (e.code === 'Space' && !e.target.closest('input,select,textarea')) {
      view.spaceDown = true;
      if (interaction.mode === 'none') canvas.style.cursor = 'grab';
    }
    if (e.key === 'F1') { e.preventDefault(); act('openHelp'); return; }
    if (e.key === 'F3') { e.preventDefault(); $('btnSnapMaster').click(); return; }
    if (e.key === 'Escape') {
      hideTooltip();
      if (!$('confirmBackdrop').hidden) { $('btnConfirmCancel').click(); return; }
      if (!$('layersBackdrop').hidden) { closeLayers(false); return; }
      if (!$('settingsBackdrop').hidden) { $('settingsBackdrop').hidden = true; return; }
      if (!$('shapeDialogBackdrop').hidden) { closeShapeDialog(); return; }
      if (!$('arrayBackdrop').hidden) { $('arrayBackdrop').hidden=true; return; }
      if (!$('scaleBackdrop').hidden) { $('scaleBackdrop').hidden=true; return; }
      if ($('camBackdrop') && !$('camBackdrop').hidden) { $('camBackdrop').hidden=true; return; }
      if ($('licenseBackdrop') && !$('licenseBackdrop').hidden) { closeLicenseModal(); return; }
      if ($('costBackdrop') && !$('costBackdrop').hidden) { closeCostModal(); return; }
      if (drawTool === 'contour' && selectedContours.size > 0) {
        selectedContours.clear();
        renderContourBar();
        drawCanvas();
        return;
      }
      if (freeRotate.active) { exitFreeRotate(); return; }
      setDrawTool('select');
      if (!$('textPromptBackdrop').hidden) { closeQuickText(); return; }
      hideMenus();
      return;
    }
    if (e.target.closest('input,select,textarea')) return;
    if (!state || state.busy) return;

    if (e.code === 'KeyR' && !e.ctrlKey && !e.altKey && drawTool === 'select' && state.layout && state.layout.selectedCount > 0 && !state.layout.reviewMode) {
      e.preventDefault();
      if (freeRotate.active) exitFreeRotate();
      else enterFreeRotate();
      return;
    }
    if (freeRotate.active && !e.ctrlKey && !e.altKey && ((e.key >= '0' && e.key <= '9') || e.key === '-' || e.key === '+')) {
      var angInp = $('inpCustomAngle');
      if (angInp && !angInp.disabled) {
        e.preventDefault();
        angInp.focus();
        angInp.value = e.key;
        return;
      }
    }

    if (e.key === 'Delete' && selectedGraphicId) { e.preventDefault(); act('removeGraphic',{id:selectedGraphicId}); selectedGraphicId=null; selectedGraphicSheetIndex=-1; return; }
    if (e.ctrlKey && e.code === 'KeyZ') { e.preventDefault(); act('undo'); return; }
    if (e.ctrlKey && e.code === 'KeyC') { e.preventDefault(); act('copy'); return; }
    if (e.ctrlKey && e.code === 'KeyX') { e.preventDefault(); act('cut'); return; }
    if (e.ctrlKey && e.code === 'KeyV') { e.preventDefault(); act('paste'); return; }
    if (e.ctrlKey && e.code === 'KeyA') {
      e.preventDefault();
      if (drawTool === 'contour') {
        selectedContours.clear();
        for (var cai = 0; cai < camContourIndex.length; cai++) {
          selectedContours.set(camContourIndex[cai].key, { pi: camContourIndex[cai].pi, ci: camContourIndex[cai].ci });
        }
        renderContourBar();
        drawCanvas();
      } else {
        act('selectAll');
      }
      return;
    }

    if (e.code === 'KeyG' && !e.ctrlKey && !e.altKey) {
      e.preventDefault();
      if ($('btnGridToggle')) $('btnGridToggle').click();
      return;
    }
    if (e.code === 'KeyM' && !e.ctrlKey && !e.altKey) {
      e.preventDefault();
      setDrawTool(drawTool === 'measure' ? 'select' : 'measure');
      return;
    }
    if (e.code === 'KeyQ' || e.code === 'KeyE') {
      e.preventDefault();
      act('rotate', { deg: (e.code === 'KeyQ' ? 1 : -1) * (e.shiftKey ? 1 : 15), individually: false });
      return;
    }
    var step = e.shiftKey ? 0.1 : 1.0;
    if (e.key === 'ArrowLeft') { e.preventDefault(); act('moveDelta', { dx: -step, dy: 0 }); }
    else if (e.key === 'ArrowRight') { e.preventDefault(); act('moveDelta', { dx: step, dy: 0 }); }
    else if (e.key === 'ArrowUp') { e.preventDefault(); act('moveDelta', { dx: 0, dy: step }); }
    else if (e.key === 'ArrowDown') { e.preventDefault(); act('moveDelta', { dx: 0, dy: -step }); }
  });
  window.addEventListener('keyup', function (e) {
    if (e.code === 'Space') {
      view.spaceDown = false;
      if (interaction.mode === 'none') canvas.style.cursor = 'crosshair';
    }
  });
  var updateBusy = false;
  var updateNotesLoadedFor = '';

  function setUpdateBusy(busy) {
    updateBusy = !!busy;
    ['btnCloseUpdateDlg', 'btnLaterUpdate', 'btnSkipUpdate', 'btnInstallUpdate'].forEach(function (id) {
      if ($(id)) $(id).disabled = updateBusy;
    });
  }

  function renderUpdateModal(errMsg) {
    var upd = state && state.update ? state.update : null;
    if (!upd) return;
    if ($('updateDlgSub')) {
      $('updateDlgSub').textContent = upd.currentVersion + (upd.latestVersion ? ' → ' + upd.latestVersion : '');
    }
    if ($('updateStatusText')) {
      $('updateStatusText').textContent = upd.hasNewer
        ? I18N.t('js.updAvailable').replace('{latest}', upd.latestVersion).replace('{cur}', upd.currentVersion)
        : I18N.t('js.updUpToDate').replace('{cur}', upd.currentVersion);
    }
    if ($('btnInstallUpdate')) {
      $('btnInstallUpdate').hidden = !upd.hasNewer;
      $('btnInstallUpdate').textContent = upd.canInstall ? I18N.t('upd.install') : I18N.t('upd.download');
    }
    if ($('btnSkipUpdate')) $('btnSkipUpdate').hidden = !upd.hasNewer;
    if (errMsg !== undefined && $('updateErrorText')) {
      $('updateErrorText').textContent = errMsg || '';
      $('updateErrorText').hidden = !errMsg;
    }
  }

  function openUpdateModal() {
    var upd = state && state.update ? state.update : null;
    setUpdateBusy(false);
    if ($('updateProgressWrap')) $('updateProgressWrap').hidden = true;
    renderUpdateModal('');
    if ($('updateBackdrop')) $('updateBackdrop').hidden = false;
    if (upd && upd.latestVersion && updateNotesLoadedFor !== upd.latestVersion) {
      updateNotesLoadedFor = upd.latestVersion;
      if ($('updateNotesBox')) $('updateNotesBox').textContent = I18N.t('js.updNotesLoading');
      act('getUpdateNotes');
    }
  }

  function closeUpdateModal() {
    if (!updateBusy && $('updateBackdrop')) $('updateBackdrop').hidden = true;
  }

  Caramel.on('openUpdateModal', function () { openUpdateModal(); });
  Caramel.on('updateNotes', function (m) {
    if (!$('updateNotesBox')) return;
    var items = (m && m.items) ? m.items : [];
    if (items.length === 0) {
      $('updateNotesBox').textContent = I18N.t('js.updNotesEmpty');
      return;
    }
    $('updateNotesBox').textContent = items.map(function (it) {
      return 'v' + it.version + '\n' + it.text;
    }).join('\n\n');
  });
  Caramel.on('updateProgress', function (m) {
    var pct = m && typeof m.progress === 'number' ? Math.max(0, Math.min(100, m.progress)) : 0;
    if ($('updateProgressWrap')) $('updateProgressWrap').hidden = false;
    if ($('updateProgressFill')) $('updateProgressFill').style.width = pct + '%';
    if ($('updateProgressText')) $('updateProgressText').textContent = I18N.t('js.updDownloading').replace('{pct}', String(pct));
  });
  Caramel.on('updateError', function (m) {
    setUpdateBusy(false);
    if ($('updateProgressWrap')) $('updateProgressWrap').hidden = true;
    renderUpdateModal(m && m.message ? m.message : '');
  });

  function handleUpdateButtonClick() {
    var upd = state && state.update ? state.update : null;
    if (upd && (upd.available || upd.hasNewer)) {
      openUpdateModal();
    } else {
      act('checkUpdates', { interactive: true });
    }
  }

  if ($('btnUpdate')) $('btnUpdate').onclick = handleUpdateButtonClick;
  if ($('appVersion')) $('appVersion').onclick = handleUpdateButtonClick;
  if ($('btnCheckUpdatesNow')) $('btnCheckUpdatesNow').onclick = function () { act('checkUpdates', { interactive: true }); };
  if ($('btnCloseUpdateDlg')) $('btnCloseUpdateDlg').onclick = closeUpdateModal;
  if ($('btnLaterUpdate')) $('btnLaterUpdate').onclick = closeUpdateModal;
  if ($('btnSkipUpdate')) {
    $('btnSkipUpdate').onclick = function () {
      var upd = state && state.update ? state.update : null;
      if (upd && upd.latestVersion) act('skipUpdateVersion', { version: upd.latestVersion });
      closeUpdateModal();
    };
  }
  if ($('btnInstallUpdate')) {
    $('btnInstallUpdate').onclick = function () {
      var upd = state && state.update ? state.update : null;
      setUpdateBusy(!!(upd && upd.canInstall));
      renderUpdateModal('');
      act('installUpdate');
    };
  }

  if ($('btnLicense')) $('btnLicense').onclick = function () { openLicenseModal(''); };
  if ($('btnCloseLicenseDlg')) $('btnCloseLicenseDlg').onclick = closeLicenseModal;
  if ($('btnCancelLicenseDlg')) $('btnCancelLicenseDlg').onclick = closeLicenseModal;
  if ($('btnCopyMachineId')) {
    $('btnCopyMachineId').onclick = function () {
      var val = $('licMachineId').value || '';
      if (navigator.clipboard && navigator.clipboard.writeText) navigator.clipboard.writeText(val).catch(function () {});
      $('licMachineId').select();
      try { document.execCommand('copy'); } catch (ex) {}
      $('statusMessage').textContent = I18N.t('js.machineIdCopied');
    };
  }
  if ($('btnLicLoadFile')) $('btnLicLoadFile').onclick = function () { act('licenseLoadFile'); };
  if ($('btnLicStartTrial')) {
    $('btnLicStartTrial').onclick = function () {
      setLicenseBusy(true);
      renderLicenseModal('');
      act('licenseStartTrial');
    };
  }
  if ($('btnLicActivate')) {
    $('btnLicActivate').onclick = function () {
      setLicenseBusy(true);
      renderLicenseModal('');
      act('licenseActivate', { key: $('licKeyInput').value || '' });
    };
  }
  if ($('btnLicRelease')) {
    $('btnLicRelease').onclick = function () {
      openConfirm(I18N.t('js.licRelTitle'), I18N.t('js.licRelBody'), I18N.t('js.licRelOk'), function () {
        setLicenseBusy(true);
        act('licenseRelease');
      });
    };
  }
  if ($('btnLicBuy')) $('btnLicBuy').onclick = function () { act('openLicenseBuy'); };

  // ── Cost Calculator & Estimate Modal ────────────────────────────
  var costState = { report: null, settings: null, draftRates: [], reportHeader: null, companies: [], activeTab: 'estimate', dragX: 0, dragY: 0 };

  function resetCostModalPosition() {
    costState.dragX = 0;
    costState.dragY = 0;
    var modal = $('costBackdrop') ? $('costBackdrop').querySelector('.cn-cost-modal') : null;
    if (modal) {
      modal.classList.remove('is-dragging');
      modal.style.transform = '';
    }
  }

  function openCostModal() {
    resetCostModalPosition();
    if ($('costBackdrop')) $('costBackdrop').hidden = false;
    setCostTab('estimate');
    act('getCostEstimate');
  }

  function closeCostModal() {
    if ($('costBackdrop')) $('costBackdrop').hidden = true;
  }

  (function initCostModalDrag() {
    var backdrop = $('costBackdrop');
    if (!backdrop) return;
    var modal = backdrop.querySelector('.cn-cost-modal');
    var head = modal ? modal.querySelector('.cn-drawer-head') : null;
    if (!modal || !head) return;

    var dragging = false;
    var startX = 0, startY = 0, baseX = 0, baseY = 0;
    var minDx = 0, maxDx = 0, minDy = 0, maxDy = 0;

    head.addEventListener('pointerdown', function (e) {
      if (e.button !== 0) return;
      if (e.target.closest('button, a, input, select, textarea')) return;
      e.preventDefault();
      var rect = modal.getBoundingClientRect();
      var vw = window.innerWidth;
      var vh = window.innerHeight;
      var keepVisibleX = Math.min(120, Math.max(40, rect.width * 0.25));
      var headerH = head.offsetHeight || 48;
      minDx = keepVisibleX - rect.right;
      maxDx = (vw - keepVisibleX) - rect.left;
      if (maxDx < minDx) maxDx = minDx;
      minDy = -rect.top;
      maxDy = (vh - headerH) - rect.top;
      if (maxDy < minDy) maxDy = minDy;

      dragging = true;
      startX = e.clientX;
      startY = e.clientY;
      baseX = costState.dragX;
      baseY = costState.dragY;
      modal.classList.add('is-dragging');
    });

    window.addEventListener('pointermove', function (e) {
      if (!dragging) return;
      var dx = Math.max(minDx, Math.min(maxDx, e.clientX - startX));
      var dy = Math.max(minDy, Math.min(maxDy, e.clientY - startY));
      costState.dragX = baseX + dx;
      costState.dragY = baseY + dy;
      modal.style.transform = 'translate3d(' + Math.round(costState.dragX) + 'px, ' + Math.round(costState.dragY) + 'px, 0)';
    });

    function stopDrag() {
      if (!dragging) return;
      dragging = false;
      modal.classList.remove('is-dragging');
    }

    window.addEventListener('pointerup', stopDrag);
    window.addEventListener('pointercancel', stopDrag);
  })();

  function setCostTab(tab) {
    costState.activeTab = tab;
    if ($('tabCostEstimate')) $('tabCostEstimate').classList.toggle('is-on', tab === 'estimate');
    if ($('tabCostPrices')) $('tabCostPrices').classList.toggle('is-on', tab === 'prices');
    if ($('tabCostHeader')) $('tabCostHeader').classList.toggle('is-on', tab === 'header');
    if ($('costPaneEstimate')) $('costPaneEstimate').hidden = tab !== 'estimate';
    if ($('costPanePrices')) $('costPanePrices').hidden = tab !== 'prices';
    if ($('costPaneHeader')) $('costPaneHeader').hidden = tab !== 'header';
  }

  function fmtMoney(v, cur) {
    var n = Number(v || 0);
    return n.toLocaleString('ru-RU', { minimumFractionDigits: 2, maximumFractionDigits: 2 }) + ' ' + (cur || '₽');
  }

  function renderCostModal() {
    var r = costState.report;
    var s = costState.settings;
    if (s) {
      if ($('selCostPricingMode')) $('selCostPricingMode').value = String(s.pricingMode != null ? s.pricingMode : 0);
      if ($('selCostLaserPower')) $('selCostLaserPower').value = String(s.laserPowerKw != null ? s.laserPowerKw : 3);
      if ($('selCostAssistGas')) $('selCostAssistGas').value = String(s.assistGas != null ? s.assistGas : 0);
      if ($('inpCostMachineHour')) $('inpCostMachineHour').value = String(s.machineHourRate != null ? s.machineHourRate : 3500);
      if ($('inpCostDynamics')) $('inpCostDynamics').value = String(s.dynamicsFactor != null ? s.dynamicsFactor : 1.2);
      if ($('costMachineHourWrap')) $('costMachineHourWrap').style.opacity = (s.pricingMode === 1) ? '1' : '0.65';
      if ($('selCostCurrency')) $('selCostCurrency').value = s.currencySymbol || '₽';
      if ($('selCostMetalMode')) $('selCostMetalMode').value = String(s.metalMode != null ? s.metalMode : 0);
      if ($('chkCostBends')) $('chkCostBends').checked = !!s.includeBends;
      if ($('inpCostDefBend')) $('inpCostDefBend').value = String(s.defaultBendPrice != null ? s.defaultBendPrice : 30);
      if ($('inpCostMarkup')) $('inpCostMarkup').value = String(s.markupPercent != null ? s.markupPercent : 0);
      if ($('inpCostMetalMarkup')) $('inpCostMetalMarkup').value = String(s.metalMarkupPercent != null ? s.metalMarkupPercent : 10);
      if ($('inpCostSheetPrep')) $('inpCostSheetPrep').value = String(s.sheetPrepPrice != null ? s.sheetPrepPrice : 100);
      if ($('inpCostEngrave')) $('inpCostEngrave').value = String(s.engravePricePerMeter != null ? s.engravePricePerMeter : 30);
      if ($('inpCostMinOrder')) $('inpCostMinOrder').value = String(s.minimumOrderCost != null ? s.minimumOrderCost : 0);
      if ($('inpCostVat')) $('inpCostVat').value = String(s.vatPercent != null ? s.vatPercent : 0);
      if ($('costBendPriceWrap')) $('costBendPriceWrap').style.opacity = s.includeBends ? '1' : '0.45';
    }
    if (r) {
      var cur = r.currencySymbol || '₽';
      var kpis = [
        { lbl: I18N.t('js.costMetal'), val: fmtMoney(r.metalCost, cur) },
        { lbl: I18N.t('js.costCut'), val: fmtMoney(r.cutCost, cur) },
        { lbl: I18N.t('js.costPierce'), val: fmtMoney(r.pierceCost, cur) }
      ];
      if (r.engraveCost > 0) kpis.push({ lbl: I18N.t('js.costEngrave'), val: fmtMoney(r.engraveCost, cur) });
      if (r.includeBends) kpis.push({ lbl: I18N.t('js.costBend'), val: fmtMoney(r.bendCost, cur) });
      if (r.sheetPrepCost > 0) kpis.push({ lbl: I18N.t('js.costPrep'), val: fmtMoney(r.sheetPrepCost, cur) });
      if (Math.abs(r.markupPercent || 0) > 1e-6) kpis.push({ lbl: I18N.t('js.costMarkup') + ' (' + r.markupPercent + '%)', val: fmtMoney(r.markupCost, cur) });
      if (r.minimumOrderAdjustment > 0) kpis.push({ lbl: I18N.t('js.costMinOrderAdj'), val: fmtMoney(r.minimumOrderAdjustment, cur) });
      if ((r.vatPercent || 0) > 0) kpis.push({ lbl: I18N.t('js.costVat') + ' (' + r.vatPercent + '%)', val: fmtMoney(r.vatCost, cur) });
      if ((r.estimatedTotalMinutes || 0) > 0) kpis.push({ lbl: I18N.t('js.costTime'), val: Number(r.estimatedTotalMinutes || 0).toFixed(1) + ' мин' });
      kpis.push({ lbl: I18N.t('js.costTotal'), val: fmtMoney(r.totalCost, cur), total: true });

      if ($('costKpis')) {
        $('costKpis').innerHTML = kpis.map(function (k) {
          return '<div class="cn-cost-kpi' + (k.total ? ' is-total' : '') + '"><div class="k-lbl">' + escapeHtml(k.lbl) + '</div><div class="k-val">' + escapeHtml(k.val) + '</div></div>';
        }).join('');
      }
      if ($('costMetaLine')) {
        $('costMetaLine').textContent = I18N.t('js.costMeta')
          .replace('{sh}', String(r.sheetCount || 0))
          .replace('{p}', String(r.partCount || 0))
          .replace('{c}', ((r.totalCutLengthMm || 0) / 1000).toFixed(2))
          .replace('{pr}', String(r.totalPierces || 0))
          .replace('{m1}', Number(r.totalPartMassKg || 0).toFixed(2))
          .replace('{m2}', Number(r.totalBlankMassKg || 0).toFixed(2))
          .replace('{rem}', fmtMoney(r.remnantValueEstimate || 0, cur));
      }
      if ($('costWarnings')) {
        var warns = r.warnings || [];
        $('costWarnings').hidden = warns.length === 0;
        $('costWarnings').innerHTML = warns.length > 0
          ? '<ul>' + warns.map(function (w) { return '<li>' + escapeHtml(w) + '</li>'; }).join('') + '</ul>'
          : '';
      }
      if ($('costPartsBody')) {
        var rows = r.parts || [];
        if (rows.length === 0) {
          $('costPartsBody').innerHTML = '<tr><td colspan="16" style="text-align:center;padding:18px;color:var(--cu-ink-2)">' + escapeHtml(I18N.t('js.costEmpty')) + '</td></tr>';
        } else {
          $('costPartsBody').innerHTML = rows.map(function (p) {
            var partMin = Number(p.estimatedCutMinutes || 0) + Number(p.estimatedPierceMinutes || 0);
            var thumb = p.svgThumbnail || '';
            return '<tr>' +
              '<td class="cn-cost-thumb">' + thumb + '</td>' +
              '<td title="' + escapeHtml(p.matchedRateInfo || '') + '">' + escapeHtml(p.name) + '</td>' +
              '<td>' + escapeHtml(p.material) + '</td>' +
              '<td class="num">' + Number(p.thicknessMm || 0).toFixed(1) + '</td>' +
              '<td class="num">' + p.quantity + '</td>' +
              '<td class="num">' + ((p.cutLengthMm || 0) / 1000).toFixed(2) + '</td>' +
              '<td class="num">' + p.pierceCount + '</td>' +
              '<td class="num" title="' + escapeHtml((Number(p.cutSpeedMmPerMin || 0) / 1000).toFixed(2) + ' m/min · ' + (p.assistGas || '')) + '">' + partMin.toFixed(2) + '</td>' +
              '<td class="num">' + p.bendCount + '</td>' +
              '<td class="num">' + Number(p.massKg || 0).toFixed(2) + '</td>' +
              '<td class="num">' + Number(p.metalCost || 0).toFixed(2) + '</td>' +
              '<td class="num">' + Number(p.cutCost || 0).toFixed(2) + '</td>' +
              '<td class="num">' + Number(p.pierceCost || 0).toFixed(2) + '</td>' +
              '<td class="num">' + Number(p.engraveCost || 0).toFixed(2) + '</td>' +
              '<td class="num">' + Number(p.bendCost || 0).toFixed(2) + '</td>' +
              '<td class="num"><b>' + fmtMoney(p.totalCost, cur) + '</b></td>' +
              '</tr>';
          }).join('');
        }
      }
    }
    renderCostPriceList();
    renderReportHeaderUi();
  }

  function fillPartyInputs(prefix, company) {
    var c = company || {};
    if ($('inp' + prefix + 'Name')) $('inp' + prefix + 'Name').value = c.name || '';
    if ($('inp' + prefix + 'Inn')) $('inp' + prefix + 'Inn').value = c.innKpp || '';
    if ($('inp' + prefix + 'Address')) $('inp' + prefix + 'Address').value = c.address || '';
    if ($('inp' + prefix + 'Phone')) $('inp' + prefix + 'Phone').value = c.phone || '';
    if ($('inp' + prefix + 'Email')) $('inp' + prefix + 'Email').value = c.email || '';
    if ($('inp' + prefix + 'Contact')) $('inp' + prefix + 'Contact').value = c.contactPerson || '';
    if ($('inp' + prefix + 'Bank')) $('inp' + prefix + 'Bank').value = c.bankDetails || '';
  }

  function renderReportHeaderUi() {
    var h = costState.reportHeader || {};
    var list = costState.companies || [];
    if ($('inpHdrDocTitle')) $('inpHdrDocTitle').value = h.documentTitle || '';
    if ($('inpHdrDocNum')) $('inpHdrDocNum').value = h.documentNumber || '';
    if ($('inpQuickDocNum')) $('inpQuickDocNum').value = h.documentNumber || '';
    if ($('inpHdrOrder')) $('inpHdrOrder').value = h.orderTitle || '';
    if ($('inpHdrNotes')) $('inpHdrNotes').value = h.notes || '';

    function fillSelect(sel, selectedId, roleFilter) {
      if (!sel) return;
      var filtered = list.filter(function (c) {
        return !roleFilter || c.role === 'both' || c.role === roleFilter;
      });
      var opts = '<option value="">' + escapeHtml(I18N.t('js.selectCompany')) + '</option>' +
        filtered.map(function (c) {
          return '<option value="' + escapeHtml(c.id) + '">' + escapeHtml(c.name) + '</option>';
        }).join('');
      sel.innerHTML = opts;
      sel.value = filtered.some(function (c) { return c.id === selectedId; }) ? selectedId : '';
    }

    fillSelect($('selQuickContractor'), h.contractorId || '', 'contractor');
    fillSelect($('selHdrContractor'), h.contractorId || '', 'contractor');
    fillSelect($('selQuickCustomer'), h.customerId || '', 'customer');
    fillSelect($('selHdrCustomer'), h.customerId || '', 'customer');

    var curContractor = list.find(function (c) { return c.id === h.contractorId; }) || h.contractor;
    var curCustomer = list.find(function (c) { return c.id === h.customerId; }) || h.customer;
    fillPartyInputs('Contractor', curContractor);
    fillPartyInputs('Customer', curCustomer);
  }

  function pushReportHeader() {
    act('updateReportHeader', {
      documentTitle: $('inpHdrDocTitle') ? $('inpHdrDocTitle').value : '',
      documentNumber: $('inpHdrDocNum') ? $('inpHdrDocNum').value : ($('inpQuickDocNum') ? $('inpQuickDocNum').value : ''),
      orderTitle: $('inpHdrOrder') ? $('inpHdrOrder').value : '',
      notes: $('inpHdrNotes') ? $('inpHdrNotes').value : '',
      contractorId: $('selHdrContractor') ? $('selHdrContractor').value : '',
      customerId: $('selHdrCustomer') ? $('selHdrCustomer').value : ''
    });
  }

  function savePartyProfile(role, prefix, selId) {
    var existingId = $(selId) ? $(selId).value : '';
    var name = $('inp' + prefix + 'Name') ? $('inp' + prefix + 'Name').value.trim() : '';
    var list = costState.companies || [];
    var existing = list.find(function (c) { return c.id === existingId; });
    var idToSave = (existing && existing.name.toLowerCase() === name.toLowerCase()) ? existing.id : '';
    act('saveCompanyProfile', {
      id: idToSave,
      role: role,
      assignAs: role,
      name: name,
      innKpp: $('inp' + prefix + 'Inn') ? $('inp' + prefix + 'Inn').value : '',
      address: $('inp' + prefix + 'Address') ? $('inp' + prefix + 'Address').value : '',
      phone: $('inp' + prefix + 'Phone') ? $('inp' + prefix + 'Phone').value : '',
      email: $('inp' + prefix + 'Email') ? $('inp' + prefix + 'Email').value : '',
      contactPerson: $('inp' + prefix + 'Contact') ? $('inp' + prefix + 'Contact').value : '',
      bankDetails: $('inp' + prefix + 'Bank') ? $('inp' + prefix + 'Bank').value : ''
    });
  }

  function renderCostPriceList() {
    var body = $('costPricesBody');
    if (!body) return;
    var filterEl = $('selPriceMatFilter');
    var curFilter = filterEl ? filterEl.value : '';
    if (filterEl) {
      var mats = [];
      costState.draftRates.forEach(function (r) {
        var m = (r.material || '').trim();
        if (m && mats.indexOf(m) < 0) mats.push(m);
      });
      var optsHtml = '<option value="">' + escapeHtml(I18N.t('js.allMaterials')) + ' (' + costState.draftRates.length + ')</option>' +
        mats.map(function (m) { return '<option value="' + escapeHtml(m) + '">' + escapeHtml(m) + '</option>'; }).join('');
      filterEl.innerHTML = optsHtml;
      filterEl.value = mats.indexOf(curFilter) >= 0 ? curFilter : '';
      curFilter = filterEl.value;
    }
    body.innerHTML = '';
    costState.draftRates.forEach(function (r, idx) {
      if (curFilter && (r.material || '').trim() !== curFilter) return;
      var tr = document.createElement('tr');
      tr.innerHTML =
        '<td><input type="text" data-cr-idx="' + idx + '" data-cr-field="material" value="' + escapeHtml(r.material) + '"></td>' +
        '<td class="num"><input type="number" step="0.1" min="0" data-cr-idx="' + idx + '" data-cr-field="thicknessMm" value="' + r.thicknessMm + '"></td>' +
        '<td class="num"><input type="number" step="1" min="0" data-cr-idx="' + idx + '" data-cr-field="cutPricePerMeter" value="' + r.cutPricePerMeter + '"></td>' +
        '<td class="num"><input type="number" step="0.5" min="0" data-cr-idx="' + idx + '" data-cr-field="piercePrice" value="' + r.piercePrice + '"></td>' +
        '<td class="num"><input type="number" step="1" min="0" data-cr-idx="' + idx + '" data-cr-field="metalPricePerKg" value="' + r.metalPricePerKg + '"></td>' +
        '<td class="num"><input type="number" step="10" min="0" data-cr-idx="' + idx + '" data-cr-field="metalPricePerM2" value="' + r.metalPricePerM2 + '"></td>' +
        '<td class="num"><input type="number" step="1" min="0" data-cr-idx="' + idx + '" data-cr-field="bendPrice" value="' + r.bendPrice + '"></td>' +
        '<td><button type="button" class="cu-icon-btn" data-cr-del="' + idx + '" title="' + escapeHtml(I18N.t('js.delRowTip')) + '">✕</button></td>';
      body.appendChild(tr);
    });
  }

  function collectDraftRatesFromDom() {
    if (!$('costPricesBody')) return;
    $('costPricesBody').querySelectorAll('input[data-cr-idx]').forEach(function (inp) {
      var idx = parseInt(inp.dataset.crIdx, 10);
      var fld = inp.dataset.crField;
      if (isNaN(idx) || !costState.draftRates[idx]) return;
      if (fld === 'material') costState.draftRates[idx].material = inp.value.trim();
      else costState.draftRates[idx][fld] = parseFloat(inp.value) || 0;
    });
  }

  function pushCostSettings() {
    collectDraftRatesFromDom();
    act('updateCostSettings', {
      pricingMode: $('selCostPricingMode') ? parseInt($('selCostPricingMode').value, 10) : 0,
      laserPowerKw: $('selCostLaserPower') ? (parseFloat($('selCostLaserPower').value) || 3) : 3,
      assistGas: $('selCostAssistGas') ? parseInt($('selCostAssistGas').value, 10) : 0,
      machineHourRate: $('inpCostMachineHour') ? (parseFloat($('inpCostMachineHour').value) || 0) : 3500,
      dynamicsFactor: $('inpCostDynamics') ? Math.max(1, Math.min(3, parseFloat($('inpCostDynamics').value) || 1.2)) : 1.2,
      currencySymbol: $('selCostCurrency') ? $('selCostCurrency').value : '₽',
      metalMode: $('selCostMetalMode') ? parseInt($('selCostMetalMode').value, 10) : 0,
      includeBends: $('chkCostBends') ? !!$('chkCostBends').checked : false,
      defaultBendPrice: $('inpCostDefBend') ? (parseFloat($('inpCostDefBend').value) || 0) : 30,
      markupPercent: $('inpCostMarkup') ? (parseFloat($('inpCostMarkup').value) || 0) : 0,
      metalMarkupPercent: $('inpCostMetalMarkup') ? (parseFloat($('inpCostMetalMarkup').value) || 0) : 10,
      sheetPrepPrice: $('inpCostSheetPrep') ? (parseFloat($('inpCostSheetPrep').value) || 0) : 0,
      engravePricePerMeter: $('inpCostEngrave') ? (parseFloat($('inpCostEngrave').value) || 0) : 0,
      minimumOrderCost: $('inpCostMinOrder') ? (parseFloat($('inpCostMinOrder').value) || 0) : 0,
      vatPercent: $('inpCostVat') ? (parseFloat($('inpCostVat').value) || 0) : 0,
      priceList: costState.draftRates
    });
  }

  if ($('btnCostCalc')) $('btnCostCalc').onclick = openCostModal;
  if ($('btnCloseCostDlg')) $('btnCloseCostDlg').onclick = closeCostModal;
  if ($('btnCloseCostFoot')) $('btnCloseCostFoot').onclick = closeCostModal;
  if ($('tabCostEstimate')) $('tabCostEstimate').onclick = function () { setCostTab('estimate'); };
  if ($('tabCostPrices')) $('tabCostPrices').onclick = function () { setCostTab('prices'); };
  if ($('tabCostHeader')) $('tabCostHeader').onclick = function () { setCostTab('header'); };
  if ($('btnEditHeaderReq')) $('btnEditHeaderReq').onclick = function () { setCostTab('header'); };
  if ($('selCostPricingMode')) $('selCostPricingMode').onchange = pushCostSettings;
  if ($('selCostLaserPower')) $('selCostLaserPower').onchange = pushCostSettings;
  if ($('selCostAssistGas')) $('selCostAssistGas').onchange = pushCostSettings;
  if ($('inpCostMachineHour')) $('inpCostMachineHour').onchange = pushCostSettings;
  if ($('inpCostDynamics')) $('inpCostDynamics').onchange = pushCostSettings;
  if ($('selCostCurrency')) $('selCostCurrency').onchange = pushCostSettings;
  if ($('selCostMetalMode')) $('selCostMetalMode').onchange = pushCostSettings;
  if ($('chkCostBends')) $('chkCostBends').onchange = pushCostSettings;
  if ($('inpCostDefBend')) $('inpCostDefBend').onchange = pushCostSettings;
  if ($('inpCostMarkup')) $('inpCostMarkup').onchange = pushCostSettings;
  if ($('inpCostMetalMarkup')) $('inpCostMetalMarkup').onchange = pushCostSettings;
  if ($('inpCostSheetPrep')) $('inpCostSheetPrep').onchange = pushCostSettings;
  if ($('inpCostEngrave')) $('inpCostEngrave').onchange = pushCostSettings;
  if ($('inpCostMinOrder')) $('inpCostMinOrder').onchange = pushCostSettings;
  if ($('inpCostVat')) $('inpCostVat').onchange = pushCostSettings;
  if ($('btnApplyPriceList')) $('btnApplyPriceList').onclick = function () { pushCostSettings(); setCostTab('estimate'); };
  if ($('btnResetPriceList')) $('btnResetPriceList').onclick = function () { act('resetCostPriceList'); };
  if ($('btnFillRatesFromHour')) $('btnFillRatesFromHour').onclick = function () {
    collectDraftRatesFromDom();
    act('fillRatesFromMachineHour', {
      pricingMode: $('selCostPricingMode') ? parseInt($('selCostPricingMode').value, 10) : 0,
      laserPowerKw: $('selCostLaserPower') ? (parseFloat($('selCostLaserPower').value) || 3) : 3,
      assistGas: $('selCostAssistGas') ? parseInt($('selCostAssistGas').value, 10) : 0,
      machineHourRate: $('inpCostMachineHour') ? (parseFloat($('inpCostMachineHour').value) || 0) : 3500,
      dynamicsFactor: $('inpCostDynamics') ? Math.max(1, Math.min(3, parseFloat($('inpCostDynamics').value) || 1.2)) : 1.2,
      priceList: costState.draftRates
    });
  };
  if ($('selQuickContractor')) $('selQuickContractor').onchange = function () {
    if ($('selHdrContractor')) $('selHdrContractor').value = $('selQuickContractor').value;
    pushReportHeader();
  };
  if ($('selQuickCustomer')) $('selQuickCustomer').onchange = function () {
    if ($('selHdrCustomer')) $('selHdrCustomer').value = $('selQuickCustomer').value;
    pushReportHeader();
  };
  if ($('inpQuickDocNum')) $('inpQuickDocNum').onchange = function () {
    if ($('inpHdrDocNum')) $('inpHdrDocNum').value = $('inpQuickDocNum').value;
    pushReportHeader();
  };
  if ($('selHdrContractor')) $('selHdrContractor').onchange = pushReportHeader;
  if ($('selHdrCustomer')) $('selHdrCustomer').onchange = pushReportHeader;
  if ($('inpHdrDocTitle')) $('inpHdrDocTitle').onchange = pushReportHeader;
  if ($('inpHdrDocNum')) $('inpHdrDocNum').onchange = pushReportHeader;
  if ($('inpHdrOrder')) $('inpHdrOrder').onchange = pushReportHeader;
  if ($('inpHdrNotes')) $('inpHdrNotes').onchange = pushReportHeader;
  if ($('btnSaveContractor')) $('btnSaveContractor').onclick = function () { savePartyProfile('contractor', 'Contractor', 'selHdrContractor'); };
  if ($('btnSaveCustomer')) $('btnSaveCustomer').onclick = function () { savePartyProfile('customer', 'Customer', 'selHdrCustomer'); };
  if ($('btnDelContractor')) $('btnDelContractor').onclick = function () {
    var id = $('selHdrContractor') ? $('selHdrContractor').value : '';
    if (id) act('deleteCompanyProfile', { id: id });
  };
  if ($('btnDelCustomer')) $('btnDelCustomer').onclick = function () {
    var id = $('selHdrCustomer') ? $('selHdrCustomer').value : '';
    if (id) act('deleteCompanyProfile', { id: id });
  };
  if ($('btnImportPriceList')) $('btnImportPriceList').onclick = function () { act('importPriceList'); };
  if ($('btnExportPriceList')) $('btnExportPriceList').onclick = function () { pushCostSettings(); act('exportPriceList'); };
  if ($('selPriceMatFilter')) $('selPriceMatFilter').onchange = function () { collectDraftRatesFromDom(); renderCostPriceList(); };
  if ($('btnAddPriceRow')) {
    $('btnAddPriceRow').onclick = function () {
      collectDraftRatesFromDom();
      var activeMat = ($('selPriceMatFilter') && $('selPriceMatFilter').value) ? $('selPriceMatFilter').value : 'Сталь';
      costState.draftRates.push({ material: activeMat, thicknessMm: 2, cutPricePerMeter: 50, piercePrice: 6, metalPricePerKg: 90, metalPricePerM2: 0, bendPrice: 25 });
      renderCostPriceList();
    };
  }
  if ($('costPricesBody')) {
    $('costPricesBody').addEventListener('change', function (e) {
      var inp = e.target.closest('input[data-cr-idx]');
      if (!inp) return;
      var idx = parseInt(inp.dataset.crIdx, 10);
      var fld = inp.dataset.crField;
      if (isNaN(idx) || !costState.draftRates[idx]) return;
      if (fld === 'metalPricePerKg' || fld === 'thicknessMm' || fld === 'material') {
        collectDraftRatesFromDom();
        var r = costState.draftRates[idx];
        var m = (r.material || '').toLowerCase();
        var dens = 7850;
        if (m.indexOf('нерж') >= 0 || m.indexOf('aisi') >= 0 || m.indexOf('inox') >= 0) dens = 8000;
        else if (m.indexOf('алюм') >= 0 || m.indexOf('амг') >= 0 || m.indexOf('alum') >= 0) dens = 2700;
        else if (m.indexOf('латун') >= 0 || m.indexOf('brass') >= 0) dens = 8500;
        else if (m.indexOf('мед') >= 0 || m.indexOf('copper') >= 0) dens = 8960;
        if (r.metalPricePerKg > 0 && r.thicknessMm > 0) {
          r.metalPricePerM2 = Math.round(r.metalPricePerKg * (r.thicknessMm / 1000) * dens);
          var m2Inp = $('costPricesBody').querySelector('input[data-cr-idx="' + idx + '"][data-cr-field="metalPricePerM2"]');
          if (m2Inp) m2Inp.value = String(r.metalPricePerM2);
        }
      }
    });
    $('costPricesBody').addEventListener('click', function (e) {
      var del = e.target.closest('[data-cr-del]');
      if (!del) return;
      collectDraftRatesFromDom();
      var idx = parseInt(del.dataset.crDel, 10);
      if (!isNaN(idx)) costState.draftRates.splice(idx, 1);
      renderCostPriceList();
    });
  }
  if ($('btnCostExportXlsx')) $('btnCostExportXlsx').onclick = function () { pushCostSettings(); act('exportCostXlsx'); };
  if ($('btnCostExportPdf')) $('btnCostExportPdf').onclick = function () { pushCostSettings(); act('exportCostPdf'); };
  function resetViewportScroll() {
    if (window.scrollX !== 0 || window.scrollY !== 0) window.scrollTo(0, 0);
    if (document.documentElement.scrollTop !== 0 || document.documentElement.scrollLeft !== 0) {
      document.documentElement.scrollTop = 0;
      document.documentElement.scrollLeft = 0;
    }
    if (document.body.scrollTop !== 0 || document.body.scrollLeft !== 0) {
      document.body.scrollTop = 0;
      document.body.scrollLeft = 0;
    }
    var shell = document.querySelector('.cn-shell');
    if (shell && (shell.scrollTop !== 0 || shell.scrollLeft !== 0)) {
      shell.scrollTop = 0;
      shell.scrollLeft = 0;
    }
  }
  window.addEventListener('scroll', resetViewportScroll, { passive: true });
  window.addEventListener('resize', function () {
    resetViewportScroll();
    drawCanvas();
    requestAnimationFrame(function () {
      resetViewportScroll();
      drawCanvas();
    });
  });
  if (typeof ResizeObserver !== 'undefined') {
    var cw = $('canvasWrap');
    if (cw) {
      new ResizeObserver(function () {
        resetViewportScroll();
        drawCanvas();
      }).observe(cw);
    }
  }

  // External file drag-and-drop (Explorer, Consysto Files, Total Commander, etc.)
  (function setupExternalFileDrop() {
    var dragDepth = 0;
    var overlay = $('fileDropOverlay');
    function isExternalFileDrag(e) {
      var dt = e && e.dataTransfer;
      if (!dt || !dt.types) return false;
      for (var i = 0; i < dt.types.length; i++) {
        if (dt.types[i] === 'Files') return true;
      }
      return false;
    }
    function hideOverlay() {
      dragDepth = 0;
      if (overlay) overlay.hidden = true;
    }
    window.addEventListener('dragenter', function (e) {
      if (!isExternalFileDrag(e)) return;
      e.preventDefault();
      dragDepth++;
      if (overlay && !(state && state.busy)) overlay.hidden = false;
    });
    window.addEventListener('dragover', function (e) {
      if (!isExternalFileDrag(e)) return;
      e.preventDefault();
      if (e.dataTransfer) e.dataTransfer.dropEffect = (state && state.busy) ? 'none' : 'copy';
      if (overlay && !(state && state.busy)) overlay.hidden = false;
    });
    window.addEventListener('dragleave', function (e) {
      if (!isExternalFileDrag(e)) return;
      dragDepth = Math.max(0, dragDepth - 1);
      if (dragDepth === 0 && overlay) overlay.hidden = true;
    });
    window.addEventListener('drop', function (e) {
      if (!isExternalFileDrag(e)) return;
      e.preventDefault();
      e.stopPropagation();
      hideOverlay();
      var files = e.dataTransfer && e.dataTransfer.files ? Array.from(e.dataTransfer.files) : [];
      if (window.chrome && window.chrome.webview) {
        if (files.length > 0 && typeof window.chrome.webview.postMessageWithAdditionalObjects === 'function') {
          window.chrome.webview.postMessageWithAdditionalObjects({ type: 'file.drop', count: files.length }, files);
        } else {
          window.chrome.webview.postMessage({ type: 'file.drop', count: files.length });
        }
      }
    });
    window.addEventListener('blur', hideOverlay);
    window.addEventListener('dragend', hideOverlay);
  })();
})();
