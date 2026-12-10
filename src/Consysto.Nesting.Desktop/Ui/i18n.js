(function () {
  'use strict';

  var curLang = 'ru';
  var snapped = false;

  var PALETTES_EN = {
    vanilla:   { name: 'Vanilla',   note: 'Warm cream and caramel' },
    pistachio: { name: 'Pistachio', note: 'Soft green and cream' },
    lavender:  { name: 'Lavender',  note: 'Lilac and milk' },
    gray:      { name: 'Gray',      note: 'Neutral, Fusion-style' },
    sky:       { name: 'Sky',       note: 'Blue and clouds' }
  };

  var PALETTES_RU = {
    vanilla:   { name: 'Ваниль',   note: 'Тёплый крем и карамель' },
    pistachio: { name: 'Фисташка', note: 'Мягкая зелень и сливки' },
    lavender:  { name: 'Лаванда',  note: 'Сиреневый и молоко' },
    gray:      { name: 'Серый',    note: 'Нейтральный, в духе Fusion' },
    sky:       { name: 'Небо',     note: 'Голубой и облака' }
  };

  var EN = {
    'app.title': 'Consysto Nesting — Contour Nesting',

    // Header
    'hdr.new': 'New',
    'hdr.newTip': 'Clear project',
    'hdr.open': 'Open',
    'hdr.openTip': 'Open project (.cnest or CypCut .lxds)',
    'hdr.addDxfTip': 'Add DXF parts',
    'hdr.save': 'Save',
    'hdr.saveTip': 'Save project (.cnest)',
    'hdr.layers': 'Layers',
    'hdr.layersTip': 'Configure layers of selected part',
    'hdr.mergeAllLayers': 'Merge layers',
    'hdr.mergeAllLayersTip': 'Merge all DXF layers into a single CUT layer without layer dialog (CypCut mode)',
    'hdr.colorByPart': 'Part colors',
    'hdr.colorByPartTip': 'Color each unique part differently',
    'hdr.license': 'License',
    'hdr.licenseTip': 'Consysto Nesting license and activation',
    'hdr.settingsTip': 'Settings & theme',
    'hdr.helpTip': 'Help & User Manual (F1)',
    'hdr.helpAria': 'Help',
    'hdr.exportDxf': '↓ Export DXF',
    'hdr.exportDxfTip': 'Export nesting layouts to DXF',
    'hdr.moreExportTip': 'Additional export formats',
    'hdr.openLxds': 'Open CypCut project (.lxds)…',
    'hdr.exportLxds': 'Export CypCut (.lxds)…',
    'hdr.exportTable': 'Numbering table (.xlsx)…',
    'hdr.exportReport': 'Production report (.xlsx)…',
    'hdr.exportCostXlsx': 'Cost estimate (.xlsx)…',
    'hdr.exportCostPdf': 'Cost estimate (.pdf)…',
    'hdr.savePng': 'Save PNG snapshot…',
    'hdr.costCalc': 'Estimate',
    'hdr.costCalcTip': 'Laser cutting cost calculator & estimate',

    // Ribbon tabs & groups
    'rib.tabNest': 'Nesting & Sheet',
    'rib.tabDraw': 'Graphics & Arrays',
    'rib.tabCam': 'Technology (CAM)',
    'rib.toggleTip': 'Collapse or expand ribbon',
    'rib.grpSheet': 'Sheet & View',
    'rib.grpEdit': 'Edit',
    'rib.grpMode': 'Mode & Layer',
    'rib.grpPrims': 'Primitives',
    'rib.grpCad': 'CAD Editor',
    'rib.grpArrays': 'Arrays',
    'rib.grpOps': 'Actions',
    'rib.grpGroup': 'Grouping',
    'rib.grpCutOrder': 'Cut Order',
    'rib.grpCam': 'CypCut Export',
    'rib.cutLayer': 'Cut',
    'rib.engrLayer': 'Engr.',

    // Ribbon tooltips & aria
    'rib.addSheetAria': 'New sheet',
    'tip.addSheet': { title: 'Add sheet', desc: 'Create a new empty nesting sheet in the project.' },
    'rib.swapXYAria': 'Rotate sheet 90°',
    'tip.swapXY': { title: 'Rotate sheet 90° ↷', desc: 'Rotate all sheets in the layout by 90° (landscape / portrait) swapping X and Y.' },
    'rib.fitSheetAria': 'Fit sheet',
    'tip.fitSheet': { title: 'Fit whole sheet', desc: 'Fit the active sheet into the viewport.', key: '2× click' },
    'rib.fitSelAria': 'Zoom to selection',
    'tip.fitSel': { title: 'Zoom to selection', desc: 'Focus the view on the selected part or contour.' },
    'rib.measureAria': 'Measure',
    'tip.measure': { title: 'Measure (lengths & diameters)', desc: 'Measure distance between points (snapping to corners, segments, and centers) or circle/arc diameter.', key: 'M' },
    'rib.remnantsAria': 'Usable remnants',
    'tip.remnants': { title: 'Show usable remnants', desc: 'Show or hide usable sheet remnants on canvas and during cutting simulation. When hidden, remnants are also omitted from .lxds and .dxf exports.' },
    'rib.undoAria': 'Undo',
    'tip.undo': { title: 'Undo action', desc: 'Revert the last layout, graphic, or contour edit.', key: 'Ctrl+Z' },
    'rib.copyAria': 'Copy',
    'tip.copy': { title: 'Copy part', desc: 'Copy selected parts on the sheet to clipboard.', key: 'Ctrl+C' },
    'rib.pasteAria': 'Paste',
    'tip.paste': { title: 'Paste part', desc: 'Paste copied or cut parts onto the current sheet.', key: 'Ctrl+V' },
    'rib.mirrorAria': 'Mirror',
    'tip.mirror': { title: 'Mirror horizontally', desc: 'Flip selected parts horizontally.' },
    'rib.scaleNestAria': 'Scale part',
    'tip.scaleNest': { title: 'Scale part', desc: 'Scale the selected part on the sheet (branches a new part definition).' },
    'rib.repPairAria': 'Replicate pair',
    'tip.repPair': { title: 'Replicate pair', desc: 'Remember the relative placement of 2 selected parts (rotation and mirror) as a locked pair and nest the whole series using this pattern.' },
    'rib.selectAria': 'Select',
    'tip.select': { title: 'Select & Move', desc: 'Select and drag parts and free graphics.', key: 'Esc' },
    'tip.segLayer': { title: 'Layer for new primitives', desc: 'Switch between cutting contour (CUT) and engraving (ENGRAVE).' },
    'rib.lineAria': 'Line',
    'tip.line': { title: 'Line segment', desc: 'Draw a straight line between two points. Object snaps active.', key: 'Shift: 45°' },
    'rib.rectAria': 'Rectangle',
    'tip.rect': { title: 'Rectangle', desc: 'Draw a rectangle or square (with Shift).', key: 'Shift: square' },
    'rib.circleAria': 'Circle',
    'tip.circle': { title: 'Circle', desc: 'Draw a circle from center to radius point.' },
    'rib.arcAria': 'Arc',
    'tip.arc': { title: '3-Point Arc', desc: 'Draw an arc: start point, end point, and bulge point.', key: '3 clicks' },
    'rib.textAria': 'Vector text',
    'tip.text': { title: 'Vector text', desc: 'Add single-stroke vector text onto the sheet in the selected layer.' },
    'rib.shapeDlgAria': 'By exact dimensions',
    'tip.shapeDlg': { title: 'Create by dimensions', desc: 'Create a shape or parametric part in exact millimeters.' },
    'rib.trimAria': 'Trim',
    'tip.trim': { title: 'Trim', desc: 'Trim a line, arc, circle, or part contour back to the nearest intersection.' },
    'rib.splitAria': 'Split part',
    'tip.split': { title: 'Split part by line', desc: 'Click a line crossing a part to split it into two independent closed parts.' },
    'rib.extendAria': 'Extend',
    'tip.extend': { title: 'Extend', desc: 'Click near the end of a line or arc to extend it to a boundary intersection.' },
    'rib.scaleDlgAria': 'Scale',
    'tip.scaleDlg': { title: 'Scale', desc: 'Resize the selected graphic entity or part contour.' },
    'rib.explodeAria': 'Explode to primitives',
    'tip.explode': { title: 'Explode to primitives', desc: 'Convert a rectangle, vector text, or part into separate lines and arcs.' },
    'rib.rectArrAria': 'Rectangular array',
    'tip.rectArr': { title: 'Rectangular array', desc: 'Duplicate the selected shape or part in an X×Y grid.' },
    'rib.circArrAria': 'Circular array',
    'tip.circArr': { title: 'Circular array', desc: 'Duplicate the selected shape or part along a circle or arc.' },
    'rib.toPartAria': 'Convert to part',
    'tip.toPart': { title: 'Convert to part', desc: 'Convert sheet graphics into a nestable part in the project list.' },
    'tip.drawUndo': { title: 'Undo', desc: 'Undo the last graphics or CAD action.', key: 'Ctrl+Z' },
    'rib.delGraphicAria': 'Delete shape',
    'tip.delGraphic': { title: 'Delete selected shape', desc: 'Remove the selected free graphic entity from the sheet.', key: 'Delete' },
    'rib.clearGraphicsAria': 'Clear graphics',
    'tip.clearGraphics': { title: 'Clear sheet graphics', desc: 'Remove all free graphics from the active sheet (parts stay intact).' },
    'rib.combineAria': 'Combine parts',
    'tip.combine': { title: 'Combine parts into block', desc: 'Group 2 or more selected parts into a single cutting block (moves and exports to CypCut as one <Block>).' },
    'rib.coedgeAria': 'Common-line cut',
    'tip.coedge': { title: 'Common-line cut (Coedge)', desc: 'Align selected parts tightly with 2 × kerf spacing to share a single cut pass.' },
    'rib.ungroupAria': 'Ungroup block',
    'tip.ungroup': { title: 'Ungroup block', desc: 'Split the selected block or coedge group back into independent parts.' },
    'rib.sortSmartAria': 'Smart cut sort',
    'tip.sortSmart': { title: 'Smart cut order', desc: 'Cut nested inner parts first, then shortest rapid travel with 2-opt optimization.' },
    'rib.sortSnakeXAria': 'Snake X',
    'tip.sortSnakeX': { title: 'Snake X sort', desc: 'Order cuts in vertical columns left to right (inner parts before outer frames).' },
    'rib.sortSnakeYAria': 'Snake Y',
    'tip.sortSnakeY': { title: 'Snake Y sort', desc: 'Order cuts in horizontal rows bottom to top (inner parts before outer frames).' },
    'rib.cutFirstAria': 'Cut first',
    'tip.cutFirst': { title: 'Move to first (#1)', desc: 'Move the selected part or block to the very start of the sheet cut queue.' },
    'rib.camOverlayAria': 'Show cut path',
    'tip.camOverlay': { title: 'Show / hide CAM path', desc: 'Toggle display of cut sequence numbers, rapid moves, cut direction, lead-ins, and microjoints.' },
    'rib.simulateAria': 'Simulate cutting',
    'tip.simulate': { title: 'Laser cutting simulation', desc: 'Run step-by-step animation of laser head movement with configured cut speed, lead-ins, and rapids.' },
    'rib.leadAria': 'Lead-in / Lead-out',
    'tip.lead': { title: 'Lead-in / Lead-out', desc: 'Toggle automatic lead-in lines outside part contours and inside holes.' },
    'rib.kerfAria': 'Kerf compensation',
    'tip.kerf': { title: 'Kerf compensation', desc: 'Toggle export of beam-width compensation (outward for contours, inward for holes).' },
    'rib.autoMjAria': 'Microjoints',
    'tip.autoMj': { title: 'Auto microjoints', desc: 'Toggle automatic microjoints (MicroConnect) on cutting contours.' },
    'rib.manMjAria': 'Manual microjoint',
    'tip.manMj': { title: 'Microjoint by click', desc: 'Click a cutting contour to add or remove a microjoint at that point.' },
    'rib.contourAria': 'Select contours',
    'tip.contour': { title: 'Select contours (Outer ↔ Inner)', desc: 'Select individual contours of a part (click, Ctrl/Shift for multi-select, or box drag) to switch Outer ↔ Inner and flip lead-in direction.' },
    'rib.camDlgAria': 'CAM parameters',
    'tip.camDlg': { title: 'Configure Lead-in, Kerf & Microjoints', desc: 'Edit lead-in type/length, kerf compensation widths, and microjoint parameters.' },
    'rib.exportRemnantsAria': 'Export remnants',
    'tip.exportRemnants': { title: 'Export usable remnants (.lxds / .dxf)', desc: 'Include remnant cut lines and size engraving when exporting to .lxds and .dxf.' },
    'rib.exportLxdsAria': 'Export CypCut',
    'tip.exportLxds': { title: 'Export CypCut program (.lxds)', desc: 'Save the layout with blocks, cut sequence, lead-ins, kerf, and microjoints as .lxds.' },

    // Left sidebar
    'left.secSheet': 'Sheet & Nesting',
    'left.preset': 'Preset',
    'left.editPresetsTip': 'Configure sheet presets',
    'left.sheetX': 'Sheet X',
    'left.sheetY': 'Sheet Y',
    'left.gap': 'Gap',
    'left.margin': 'Margin',
    'left.angleStep': 'Angle step',
    'left.angleAny': 'Any',
    'left.angleAnyTitle': 'Any angle (adaptive edge alignment and 1° refinement)',
    'left.angleAnyTip': 'Any angle (adaptive edge alignment and 1° refinement)',
    'left.time': 'Time',
    'left.eff0': '15 sec (fast)',
    'left.eff1': '30 sec',
    'left.eff2': '90 sec',
    'left.eff3': '3 min',
    'left.eff4': '5 min (thorough)',
    'left.eff5': '10 min (maximum)',
    'left.cornerPickerTip': 'Packing corner preference during refinement',
    'left.cornerAuto': 'Auto',
    'left.cornerAutoTip': 'Auto (largest remnant)',
    'left.cornerTLTip': 'Top-left corner (← ↑)',
    'left.cornerTRTip': 'Top-right corner (→ ↑)',
    'left.cornerBLTip': 'Bottom-left corner (← ↓)',
    'left.cornerBRTip': 'Bottom-right corner (→ ↓)',
    'left.optimize': 'Optimize',
    'left.stop': 'Stop',
    'left.simple': 'Simple',
    'left.simpleTip': 'Fast rectangular shelf nesting without rotation',
    'left.secEngrave': 'Part Number Engraving',
    'left.engraveTip': 'Engrave list index numbers on the ENGRAVE layer',
    'left.engraveEnable': 'Part numbers',
    'left.exportTableBtn': 'Table .xlsx',
    'left.exportTableTip': 'Download part numbering table (.xlsx)',
    'left.minSide': 'Min. side',
    'left.digitHeight': 'Digit height',
    'left.secParts': 'Project Parts',
    'left.searchPh': 'Search part…',
    'left.consolidate': 'Merge dupes',
    'left.consolidateTip': 'Find identical parts and merge their quantities',
    'left.mirrorAll': 'Mirror all',
    'left.mirrorAllTip': 'Allow or disallow automatic mirroring for all parts in the project',
    'left.partsEmpty': 'No parts yet. Drag DXF files here or click “＋ DXF”.',
    'left.splitterTip': 'Drag to resize sidebar; double-click to reset',

    // Center stage
    'stage.proposalTitle': 'AI Proposal',
    'stage.apply': 'Apply',
    'stage.reject': 'Reject',
    'stage.noLayout': 'No layout',
    'stage.noLayoutSub': 'Add parts and click “Optimize”',
    'stage.emptyTitle': 'DXF Contour Nesting',
    'stage.emptyDescHtml': 'Drag and drop <b>.dxf</b> or <b>.cnest</b> files here, or click a button below.',
    'stage.emptyAddDxf': '＋ Add DXF',
    'stage.emptyOpen': 'Open .cnest',
    'stage.selPillInit': 'Selected: 1',
    'stage.rotL15Tip': 'Rotate left 15° (Q)',
    'stage.rotR15Tip': 'Rotate right 15° (E)',
    'stage.rot90Tip': 'Rotate 90°',
    'stage.rotEach90': 'Each 90°',
    'stage.rotEach90Tip': 'Rotate each selected part around its own center',
    'stage.mirror': 'Mirror',
    'stage.mirrorTip': 'Mirror horizontally',
    'stage.alignBtn': 'Align ▾',
    'stage.alignLeft': 'Left edges',
    'stage.alignRight': 'Right edges',
    'stage.alignTop': 'Top edges',
    'stage.alignBottom': 'Bottom edges',
    'stage.alignCX': 'Centers X',
    'stage.alignCY': 'Centers Y',
    'stage.distBtn': 'Distribute ▾',
    'stage.distH': 'Horizontally',
    'stage.distV': 'Vertically',
    'stage.transferBtn': 'To sheet ▾',
    'stage.undoTip': 'Undo (Ctrl+Z)',
    'stage.contourHint': 'Click contour (Ctrl/Shift — multi)',
    'stage.contourOuter': 'Outer',
    'stage.contourOuterTip': 'Set as Outer contour (lead-in from outside)',
    'stage.contourInner': 'Inner',
    'stage.contourInnerTip': 'Set as Inner contour (lead-in from inside)',
    'stage.contourFlip': 'Outer ↔ Inner',
    'stage.contourFlipTip': 'Flip selected contour types (Outer ↔ Inner)',
    'stage.contourReset': 'Auto',
    'stage.contourResetTip': 'Reset to automatic Outer/Inner detection',
    'stage.contourAllCopies': 'All copies',
    'stage.contourAllCopiesTip': 'Apply the same contour overrides to all copies of this part',
    'stage.contourExitTip': 'Exit contour selection mode (Esc)',
    'stage.simPlayTip': 'Play / Pause',
    'stage.simStopTip': 'Stop and close simulation',
    'stage.simReady': 'Ready',
    'stage.simSliderTip': 'Scrub path',
    'stage.simSpeedLbl': 'Speed',
    'stage.simSpeedTitle': 'Cutting speed, mm/min',
    'stage.simSpeedUnit': 'mm/min',
    'stage.statusReady': 'Ready.',
    'stage.gridBtn': 'Grid',
    'tip.gridToggle': { title: 'Coordinate grid', desc: 'Show or hide the sheet grid (step is a multiple of part gap).', key: 'G' },
    'stage.snapGridChip': '⊞ Snap Grid',
    'tip.snapGrid': { title: 'Snap edges to grid', desc: 'Snap dragged part edges and corners to grid lines and intersections (hold Alt to bypass).' },
    'stage.snapMasterChip': 'OSnap',
    'tip.snapMaster': { title: 'Object Snap (OSnap)', desc: 'Toggle snapping to geometric key points.', key: 'F3' },
    'stage.snapEndChip': '□ End',
    'tip.snapEnd': { title: 'Endpoint', desc: 'Snap to endpoints of segments, arcs, and rectangle corners.' },
    'stage.snapMidChip': '△ Mid',
    'tip.snapMid': { title: 'Midpoint', desc: 'Snap to midpoints of lines and edges.' },
    'stage.snapCenterChip': '○ Center',
    'tip.snapCenter': { title: 'Center', desc: 'Snap to centers of circles, arcs, and rectangles.' },
    'stage.snapInterChip': '✕ Intersect',
    'tip.snapInter': { title: 'Intersection', desc: 'Snap to intersections of lines, arcs, and circles.' },
    'stage.sheetsHeaderInit': 'Sheets (0)',

    // Settings drawer
    'set.aria': 'Consysto Nesting Settings',
    'set.title': 'Settings',
    'set.closeTip': 'Close',
    'set.secTheme': 'Consysto Appearance',
    'set.palette': 'Palette',
    'set.theme': 'Theme',
    'set.themeSystem': 'Follow Windows',
    'set.themeLight': 'Light',
    'set.themeDark': 'Dark',
    'set.lang': 'Language',
    'set.langAuto': 'Auto',
    'set.langRu': 'Русский',
    'set.langEn': 'English',
    'set.themeHint': 'The color palette is shared across all Consysto apps.',
    'set.secNest': 'Nesting & DXF Import',
    'set.mergeAllLayers': 'Merge all DXF layers into cutting (CUT)',
    'set.softDxfImport': 'Soft DXF import (auto units, skip annotations, clean contours)',
    'set.mergeImport': 'Merge identical parts on import',
    'set.colorByPart': 'Color each unique part differently',
    'set.stitchTol': 'DXF auto-stitch',
    'set.dupTol': 'Duplicate tolerance',
    'set.defaultCorner': 'Packing corner',
    'set.cornerOptAuto': 'Auto (best remnant)',
    'set.cornerOptTL': 'Top-left (← ↑)',
    'set.cornerOptBL': 'Bottom-left (← ↓)',
    'set.cornerOptTR': 'Top-right (→ ↑)',
    'set.cornerOptBR': 'Bottom-right (→ ↓)',
    'set.secGrid': 'Coordinate Grid',
    'set.showGrid': 'Show coordinate grid on sheet',
    'set.gridMultiple': 'Multiple of part gap',
    'set.gridHintInit': 'Grid step: 5 × 8 mm = 40 mm',
    'set.snapToGrid': 'Snap part edges to grid lines and nodes',
    'set.secRemnants': 'Usable Remnants',
    'set.showRemnants': 'Show usable remnants on sheet and include in exports',
    'set.cutRemnants': 'Export usable remnants to .lxds & .dxf (cut + engrave)',
    'set.minRemnantDim': 'Min. remnant side, mm',
    'set.secLxds': 'CypCut Export (.lxds)',
    'set.lxdsPortrait': 'Portrait sheet for CypCut (rotate 90° when X > Y)',
    'set.lxdsChannel': 'Engraving layer',
    'set.ch2': 'Layer 2 (default)',
    'set.ch3': 'Layer 3',
    'set.ch4': 'Layer 4',
    'set.ch5': 'Layer 5',
    'set.ch6': 'Layer 6',
    'set.ch7': 'Layer 7',
    'set.ch8': 'Layer 8',
    'set.ch9': 'Layer 9',
    'set.ch10': 'Layer 10',
    'set.ch11': 'Layer 11',
    'set.ch12': 'Layer 12',
    'set.ch13': 'Layer 13',
    'set.ch14': 'Layer 14',
    'set.ch15': 'Layer 15',
    'set.ch1': 'Layer 1 (shared with cut)',
    'set.secPresets': 'Sheet Presets',
    'set.colName': 'Name',
    'set.colX': 'X, mm',
    'set.colY': 'Y, mm',
    'set.presetNamePh': 'Name (e.g. 1500 × 3000)',
    'set.resetPresets': 'Reset default presets',
    'set.secCad': 'Detected CAD Systems',
    'set.save': 'Save settings',
    'set.cancel': 'Cancel',

    // Layer mapping modal
    'lay.aria': 'Assign operations by DXF layer',
    'lay.title': 'DXF Layer Mapping',
    'lay.closeTip': 'Cancel',
    'lay.hint': 'Layer “0” is not auto-assigned — select an operation for each layer.',
    'lay.batchApply': 'Apply to other DXF files with the same layer set',
    'lay.errorHead': 'Check layers',
    'lay.legCut': '● Cut (CUT)',
    'lay.legEng': '● Engrave',
    'lay.legBend': '● Bend (preview only)',
    'lay.legIgn': '● Ignore',
    'lay.apply': 'Apply & Import',
    'lay.cancel': 'Cancel',

    // Confirm modal
    'cfm.title': 'Confirmation',
    'cfm.ok': 'Continue',
    'cfm.cancel': 'Cancel',

    // Parametric shape modal
    'shp.aria': 'Create shape by dimensions',
    'shp.title': 'Create by Exact Dimensions',
    'shp.mode': 'Shape',
    'shp.modeRect': 'Rectangle (optional corner radius)',
    'shp.modeDisc': 'Circle / Washer (with hole)',
    'shp.modeLine': 'Line segment',
    'shp.modeText': 'Vector text',
    'shp.target': 'Destination',
    'shp.targetSheet': 'Onto active sheet (graphics)',
    'shp.targetPart': 'Into project parts list (for nesting)',
    'shp.layer': 'Layer',
    'shp.layerCut': 'Cut (CUT)',
    'shp.layerEng': 'Engrave (ENGRAVE)',
    'shp.x': 'X coordinate',
    'shp.y': 'Y coordinate',
    'shp.w': 'Width W',
    'shp.h': 'Height H',
    'shp.r': 'Corner radius R',
    'shp.ang': 'Angle',
    'shp.outerD': 'Outer Ø',
    'shp.innerD': 'Inner hole Ø',
    'shp.text': 'Text',
    'shp.textVal': 'CONTOUR',
    'shp.textH': 'Text height',
    'shp.partName': 'Part name',
    'shp.partNamePh': 'e.g. Plate',
    'shp.qty': 'Quantity',
    'shp.create': 'Create',
    'shp.cancel': 'Cancel',

    // Array modal
    'arr.aria': 'Object array',
    'arr.title': 'Array',
    'arr.sub': 'Selected object',
    'arr.cols': 'Columns X',
    'arr.rows': 'Rows Y',
    'arr.origin': 'Spacing mode',
    'arr.gapMode': 'Gap between parts',
    'arr.pitchMode': 'Center pitch',
    'arr.stepX': 'Gap X',
    'arr.stepY': 'Gap Y',
    'arr.cx': 'Center X',
    'arr.cy': 'Center Y',
    'arr.count': 'Copy count',
    'arr.totalAng': 'Total angle',
    'arr.rotateAlong': 'Rotate objects along circle',
    'arr.build': 'Create array',
    'arr.cancel': 'Cancel',

    // Quick text modal
    'txt.aria': 'Text on sheet',
    'txt.title': 'Vector Text on Sheet',
    'txt.str': 'String',
    'txt.strVal': 'ORDER 1',
    'txt.h': 'Text height',
    'txt.ang': 'Angle',
    'txt.add': 'Add',
    'txt.cancel': 'Cancel',

    // Scale modal
    'scl.aria': 'Scale',
    'scl.title': 'Scale',
    'scl.sub': 'Selected object',
    'scl.props': 'Proportions',
    'scl.uniform': 'Uniform',
    'scl.xy': 'Independent X / Y',
    'scl.factor': 'Scale factor',
    'scl.quick': 'Quick',
    'scl.scaleX': 'Scale X',
    'scl.scaleY': 'Scale Y',
    'scl.anchor': 'Base point',
    'scl.anchorCenter': 'Object center',
    'scl.anchorOrigin': 'Sheet origin (0, 0)',
    'scl.apply': 'Apply scale',
    'scl.cancel': 'Cancel',

    // CAM modal
    'cam.title': 'Laser Cutting Technology (CypCut CAM)',
    'cam.sub': 'Settings are written directly into binary .lxds sections',
    'cam.closeTip': 'Close',
    'cam.kerf': 'Beam width compensation (Kerf)',
    'cam.outerKerf': 'Outward (contour)',
    'cam.innerKerf': 'Inward (holes)',
    'cam.lead': 'Lead-In / Lead-Out lines',
    'cam.leadStyle': 'Lead-in style',
    'cam.leadLineArc': 'Line + Arc (recommended)',
    'cam.leadLine': 'Straight line',
    'cam.leadArc': 'Arc',
    'cam.leadLen': 'Lead-in length',
    'cam.leadAng': 'Lead-in angle',
    'cam.arcR': 'Arc radius',
    'cam.leadOutLen': 'Lead-out length (0 = none)',
    'cam.mj': 'Automatic microjoints (MicroConnect)',
    'cam.mjSize': 'Microjoint width',
    'cam.mjCount': 'Count per contour',
    'cam.mjSpacing': 'By pitch (0 = by count)',
    'cam.mjMaxPart': 'Max part size (0 = all)',
    'cam.mjLeadIn': 'Add lead-in after microjoint (<LeadIn/>)',
    'cam.exportBlocks': 'Save parts & grouped clusters as CypCut blocks (<Block>)',
    'cam.showOverlay': 'Show cut path, lead-ins, and microjoints on sheet',
    'cam.save': 'Save technology',
    'cam.cancel': 'Cancel',

    // License modal
    'lic.title': 'Consysto Nesting License',
    'lic.subtitle': '30-day free trial with all features · Lifetime license at consysto.pro/en/nesting.html',
    'lic.closeTip': 'Close',
    'lic.thisPc': 'This computer',
    'lic.copy': 'Copy',
    'lic.keyLabel': 'License key (CSL1…)',
    'lic.keyPh': 'Paste the full license key from your email…',
    'lic.fromFile': 'From file…',
    'lic.trial': '30-day free trial',
    'lic.activate': 'Activate',
    'lic.release': 'Deactivate PC',
    'lic.buy': 'Buy license on consysto.pro',
    'lic.close': 'Close',

    // Common units
    'unit.mm': 'mm',
    'unit.pcs': 'pcs',

    // Dynamic strings for workspace.js
    'js.measCircleD': 'Ø = {d} mm',
    'js.measCircleR': 'R = {r} mm',
    'js.measLine': 'L = {l} mm',
    'js.sheetCaption': 'Sheet {n}/{total} · {w} × {h} mm · gap {gap} mm · util. {util}%',
    'js.snapEnd': 'End',
    'js.snapMid': 'Mid',
    'js.snapCenter': 'Center',
    'js.snapInter': 'Intersect',
    'js.snapCenterDiam': 'Center · Ø {d}',
    'js.snapDiamUnit': 'Ø {d} mm',
    'js.snapOnSeg': 'Nearest',
    'js.measStatusCircle': 'Measure: Ø = {d} mm (R = {r} mm · center X = {x}, Y = {y}).',
    'js.measStatusFirstPt': 'Measure: first point set — pick second point (Shift = 45°, RMB/Esc = reset).',
    'js.measStatusDist': 'Measure: L = {l} mm (ΔX = {dx} · ΔY = {dy} · {ang}°).',
    'js.arcCollinear': 'The three arc points are collinear — pick a bulge point off the line.',
    'js.reviewLocked': 'An AI proposal locks editing. Apply or reject it first.',
    'js.reviewPending': 'An AI proposal is pending — apply or reject it.',
    'js.dragPill': '{name} ({w}×{h} mm)',
    'js.licBadgeDefault': 'License',
    'js.engSumOn': 'from {min} mm · h {h} mm',
    'js.engSumOff': 'Off',
    'js.customPreset': 'Custom size…',
    'js.sumParts': '{items} items · {qty} pcs',
    'js.partsEmpty': 'No parts yet. Drag DXF files here or click “＋ DXF”.',
    'js.partsNoMatch': 'No parts matching “{q}”.',
    'js.numTitleDefault': 'Part index in project list',
    'js.numTitleEngraved': 'Engraved #{num}',
    'js.numTitleTooSmall': 'Skipped: smaller than min. side',
    'js.numTitleNoRoom': 'No space for engraving',
    'js.partDims': '{w} × {h} mm',
    'js.partMultiLayer': ' · layers',
    'js.partNoEngr': ' · no engr.',
    'js.delPartTip': 'Delete part',
    'js.mirrorPartTip': 'Allow auto-mirroring for this part',
    'js.mirrorSwitch': 'Mirr.',
    'js.proposalText': 'Sheets: {sheets}, parts: {parts}, utilization {util}% (current {curUtil}%). Current layout is preserved until you decide.',
    'js.optSingleTitle': 'Optimizing sheet ',
    'js.optFullTitle': 'Optimizing layout ',
    'js.optLimit': '(limit {limit})',
    'js.optPrepStage': 'Preparing contours…',
    'js.readyTitle': 'Ready to nest',
    'js.noPartsTitle': 'No parts',
    'js.readySub': '{items} item(s) ({qty} pcs) waiting to be nested',
    'js.noPartsSub': 'Add DXF files or open a .cnest project',
    'js.errLayoutTitle': 'Overlap or out of bounds — DXF export blocked',
    'js.errLayoutFallback': 'Move highlighted parts or press Ctrl+Z',
    'js.summarySheets': '{n} sh.',
    'js.summaryPlaced': 'Utilization {util}% · nested {placed} of {total} pcs',
    'js.summaryRemnant': 'Largest clean edge remnant: {sqm} m² (width {w} mm)',
    'js.summaryTight': 'Compact layout',
    'js.summaryOccupied': ' · footprint: {fp}',
    'js.selCount': 'Selected: {n}',
    'js.sheetItem': 'Sheet {n} ({c} pcs)',
    'js.newSheetItem': '+ New sheet',
    'js.sheetsHeader': 'Sheets ({n})',
    'js.sheetOne': 'Sheet 1',
    'js.emptyBadge': 'empty',
    'js.sheetTitle': 'Sheet {n}',
    'js.errorBadge': 'error',
    'js.sheetMoreTip': 'Sheet actions',
    'js.sheetMetaCount': '{n} pcs',
    'js.addSheetTip': 'Add new sheet',
    'js.ctxSelDims': '{name} ({w} × {h} mm)',
    'js.ctxSelCount': 'Parts selected: {n}',
    'js.ctxMoveToSheet': 'Move → Sheet {n} ({c} pcs)',
    'js.ctxMoveToNew': 'Move → + New sheet',
    'js.ctxRot90R': 'Rotate 90° ↷',
    'js.ctxRot90L': 'Rotate 90° ↶',
    'js.ctxRot15': 'Rotate ±15° (left / right)',
    'js.ctxRotEach90': 'Each part 90° ↷',
    'js.ctxMirror': 'Mirror horizontally',
    'js.ctxReplicatePair': 'Replicate pair',
    'js.ctxCopy': 'Copy (Ctrl+C)',
    'js.ctxCut': 'Cut (Ctrl+X)',
    'js.ctxPaste': 'Paste (Ctrl+V)',
    'js.ctxFitSel': 'Zoom to selection',
    'js.ctxFindInList': 'Find in parts list',
    'js.ctxSelectAll': 'Select all on sheet (Ctrl+A)',
    'js.ctxFitSheet': 'Fit whole sheet',
    'js.ctxRotSheet': 'Rotate sheet 90° ↷',
    'js.ctxAddSheet': 'Add new sheet',
    'js.ctxUndo': 'Undo (Ctrl+Z)',
    'js.ctxSheetTitle': 'Sheet {n} · {c} pcs',
    'js.ctxOptSheet': 'Optimize this sheet',
    'js.ctxExpDxf': 'Export DXF…',
    'js.ctxDelSheet': 'Delete sheet',
    'js.delSheetTitle': 'Delete Sheet {n}',
    'js.delSheetBody': 'Sheet contains {c} part(s). Move them to Sheet {dest} and delete this sheet?',
    'js.delSheetOk': 'Move & Delete',
    'js.delRowTip': 'Delete',
    'js.opUnassigned': 'Unassigned',
    'js.opCut': 'Cut',
    'js.opEngrave': 'Engrave',
    'js.opBend': 'Bend',
    'js.opIgnore': 'Ignore',
    'js.layerElems': '{n} elem.',
    'js.layerSummary': 'Cut: {cut} · Engrave: {engr} · Bend: {bend} · Ignore: {ign} · Unassigned: {un}. Only CUT + ENGRAVE are exported to nesting DXF.',
    'js.confirmOk': 'Continue',
    'js.layerErrFallback': 'Check layer assignments.',
    'js.newProjTitle': 'New Project',
    'js.newProjBody': 'Clear the parts list and current layout?',
    'js.newProjOk': 'Clear',
    'js.optCfmTitle': 'Optimize Layout',
    'js.optCfmBody': 'The optimizer will replace the current layout if it finds a better one. Continue?',
    'js.optCfmOk': 'Optimize',
    'js.toolMeasure': 'measure (length / Ø)',
    'js.toolMicrojoint': 'microjoint (click contour)',
    'js.toolContour': 'contours (Outer ↔ Inner)',
    'js.contourSelSummary': 'Contours: {n} ({out} outer, {inn} inner)',
    'js.contourHoverOuter': 'Contour: Outer (lead-in outside). Click or Ctrl/Shift to select.',
    'js.contourHoverInner': 'Contour: Inner (lead-in inside). Click or Ctrl/Shift to select.',
    'js.ctxSelectContours': 'Select contours (Outer ↔ Inner)…',
    'js.ctxContourOuter': 'Set Outer (lead-in outside)',
    'js.ctxContourInner': 'Set Inner (lead-in inside)',
    'js.ctxContourFlip': 'Flip Outer ↔ Inner',
    'js.ctxContourReset': 'Reset to Auto',
    'js.toolLine': 'line',
    'js.toolRect': 'rectangle',
    'js.toolCircle': 'circle',
    'js.toolArc': 'arc (3 points)',
    'js.toolText': 'text',
    'js.toolTrim': 'trim to boundary',
    'js.toolSplit': 'split part by line',
    'js.toolExtend': 'extend to boundary',
    'js.modePrefix': 'Mode: {tool} · Esc — select',
    'js.arrCircTitle': 'Circular Array',
    'js.arrRectTitle': 'Rectangular Array',
    'js.arrSubGraphic': 'Selected sheet graphic',
    'js.arrSubParts': 'Selected layout parts',
    'js.arrSubNone': 'Select a graphic object or parts',
    'js.scalePickPrompt': 'Select a graphic shape or sheet part to scale.',
    'js.scaleSubGraphic': 'Selected sheet graphic',
    'js.scaleSubPart': 'Selected part (branches a copy)',
    'js.gridHint': 'Grid step: {mult} × {base} mm = {step} mm',
    'js.simOpReady': 'Ready',
    'js.simOpRapid': 'Rapid travel',
    'js.simOpPierce': 'Pierce',
    'js.simOpEngrave': 'Engrave',
    'js.simOpLead': 'Lead-in',
    'js.simOpCut': 'Cut',
    'js.simNoPath': 'No cut path to simulate. Add parts to a sheet.',
    'js.machineIdCopied': 'Machine ID copied.',
    'js.licRelTitle': 'Deactivate Computer',
    'js.licRelBody': 'Release the license on this computer? You can activate it on another PC.',
    'js.licRelOk': 'Deactivate',
    'cost.title': 'Cutting Cost Calculator & Estimate',
    'cost.sub': 'Based on cut length, pierces, thickness, material, and bends',
    'cost.closeTip': 'Close',
    'cost.currency': 'Currency',
    'cost.metalMode': 'Metal calculation',
    'cost.modePart': 'By net part mass',
    'cost.modeBlank': 'By blank mass',
    'cost.modeSheet': 'By sheet area',
    'cost.modeNone': 'Cutting only (no metal)',
    'cost.markup': 'Markup, %',
    'cost.includeBends': 'Bends',
    'cost.defBend': 'Bend price',
    'cost.tabEstimate': 'Estimate',
    'cost.tabPrices': 'Price List',
    'cost.colPart': 'Part',
    'cost.colMat': 'Material',
    'cost.colThk': 'Thk',
    'cost.colQty': 'Qty',
    'cost.colCutM': 'Cut, m',
    'cost.colPierces': 'Pierces',
    'cost.colBends': 'Bends',
    'cost.colMass': 'Mass, kg',
    'cost.colMetal': 'Metal',
    'cost.colCutCost': 'Cut',
    'cost.colPierceCost': 'Pierce',
    'cost.colBendCost': 'Bend',
    'cost.colTotal': 'Total',
    'cost.addRate': '+ Add row',
    'cost.resetRates': 'Reset defaults',
    'cost.applyRates': 'Apply & recalculate',
    'cost.rateMat': 'Material',
    'cost.rateThk': 'Thk, mm',
    'cost.rateCut': 'Cut / 1 m',
    'cost.ratePierce': 'Pierce',
    'cost.rateKg': 'Metal / kg',
    'cost.rateM2': 'Metal / m²',
    'cost.rateBend': 'Bend',
    'cost.exportXlsx': 'Export XLSX',
    'cost.exportPdf': 'Export PDF',
    'cost.close': 'Close',
    'set.tabImport': 'Import & Names',
    'set.tabNest': 'Nesting & Grid',
    'set.tabExport': 'Sheets & Export',
    'set.tabUi': 'Appearance',
    'set.secFnParse': 'DXF File Name Analyzer',
    'set.autoParseNames': 'Extract thickness, material, quantity, and bends from file name',
    'set.fnTokensHint': 'Tokens: {name}, {mat}, {thk}, {qty}, {bends}, {bendlen} or regex:...',
    'set.fnTplPh': '{name}_{mat}_t{thk}_{qty}pcs',
    'set.resetFnTpls': 'Reset default templates',
    'set.fnTestPh': 'Test: (2)ST-DV.001(0g0,5)_1.dxf',
    'set.secImport': 'DXF Import',
    'set.secNestOnly': 'Nesting & Display',
    'js.fnMat': 'Material',
    'js.fnThk': 'Thk',
    'js.fnQty': 'Qty',
    'js.fnBends': 'Bends',
    'js.fnBendLen': 'Bend len',
    'js.fnNoMatch': 'Nothing recognized in file name',
    'js.costMetal': 'Metal',
    'js.costCut': 'Laser cutting',
    'js.costPierce': 'Piercing',
    'js.costBend': 'Bending',
    'js.costMarkup': 'Markup',
    'js.costTotal': 'Total estimate',
    'js.costMeta': 'Sheets: {sh} · Parts: {p} pcs · Cut: {c} m · Pierces: {pr} · Net/blank mass: {m1}/{m2} kg · Remnants est.: {rem}',
    'js.costEmpty': 'Add parts or run nesting to calculate the cost estimate.'
  };

  var RU = {
    'unit.mm': 'мм',
    'js.measCircleD': 'Ø = {d} мм',
    'js.measCircleR': 'R = {r} мм',
    'js.measLine': 'L = {l} мм',
    'js.sheetCaption': 'Лист {n}/{total} · {w} × {h} мм · зазор {gap} мм · заполнение {util}%',
    'js.snapEnd': 'Конец',
    'js.snapMid': 'Серед.',
    'js.snapCenter': 'Центр',
    'js.snapInter': 'Пересеч.',
    'js.snapCenterDiam': 'Центр · Ø {d}',
    'js.snapDiamUnit': 'Ø {d} мм',
    'js.snapOnSeg': 'На отрезке',
    'js.measStatusCircle': 'Линейка: Ø = {d} мм (R = {r} мм · центр X = {x}, Y = {y}).',
    'js.measStatusFirstPt': 'Линейка: первая точка зафиксирована — выберите вторую точку (Shift — 45°, ПКМ/Esc — сброс).',
    'js.measStatusDist': 'Линейка: L = {l} мм (ΔX = {dx} · ΔY = {dy} · {ang}°).',
    'js.arcCollinear': 'Три точки дуги лежат на одной прямой — выберите точку прогиба в стороне.',
    'js.reviewLocked': 'Предложение ИИ заблокировало редактирование. Примите или отклоните его.',
    'js.reviewPending': 'Есть предложение ИИ — примените или отклоните его.',
    'js.dragPill': '{name} ({w}×{h} мм)',
    'js.licBadgeDefault': 'Лицензия',
    'js.engSumOn': 'от {min} мм · h {h} мм',
    'js.engSumOff': 'Выкл.',
    'js.customPreset': 'Свой размер…',
    'js.sumParts': '{items} поз. · {qty} шт.',
    'js.partsEmpty': 'Пока нет деталей. Перетащите DXF на окно или нажмите «＋ DXF».',
    'js.partsNoMatch': 'По запросу «{q}» деталей не найдено.',
    'js.numTitleDefault': 'Номер детали в списке',
    'js.numTitleEngraved': 'Гравировка № {num} нанесена',
    'js.numTitleTooSmall': 'Пропущена: меньше мин. размера',
    'js.numTitleNoRoom': 'Нет места для гравировки',
    'js.partDims': '{w} × {h} мм',
    'js.partMultiLayer': ' · слои',
    'js.partNoEngr': ' · без грав.',
    'js.delPartTip': 'Удалить деталь',
    'js.mirrorPartTip': 'Разрешить автозеркалирование этой детали',
    'js.mirrorSwitch': 'Зерк.',
    'js.proposalText': 'Листов: {sheets}, деталей: {parts}, заполнение {util}% (сейчас {curUtil}%). Текущая раскладка защищена до вашего решения.',
    'js.optSingleTitle': 'Оптимизация листа ',
    'js.optFullTitle': 'Оптимизация раскроя ',
    'js.optLimit': '(лимит {limit})',
    'js.optPrepStage': 'Подготовка контуров…',
    'js.readyTitle': 'Готово к расчёту',
    'js.noPartsTitle': 'Нет деталей',
    'js.readySub': '{items} поз. ({qty} шт.) ждут раскладки',
    'js.noPartsSub': 'Добавьте DXF-файлы или откройте проект .cnest',
    'js.errLayoutTitle': 'Есть пересечение или выход за лист — экспорт DXF заблокирован',
    'js.errLayoutFallback': 'Сдвиньте выделенные детали или нажмите Ctrl+Z',
    'js.summarySheets': '{n} л.',
    'js.summaryPlaced': 'Заполнение {util}% · размещено {placed} из {total} шт.',
    'js.summaryRemnant': 'Крупнейший краевой остаток: {sqm} м² (ширина {w} мм)',
    'js.summaryTight': 'Плотная раскладка',
    'js.summaryOccupied': ' · занято: {fp}',
    'js.selCount': 'Выбрано: {n}',
    'js.sheetItem': 'Лист {n} ({c} дет.)',
    'js.newSheetItem': '+ Новый лист',
    'js.sheetsHeader': 'Листы ({n})',
    'js.sheetOne': 'Лист 1',
    'js.emptyBadge': 'пустой',
    'js.sheetTitle': 'Лист {n}',
    'js.errorBadge': 'ошибка',
    'js.sheetMoreTip': 'Действия с листом',
    'js.sheetMetaCount': '{n} дет.',
    'js.addSheetTip': 'Добавить новый лист',
    'js.ctxSelDims': '{name} ({w} × {h} мм)',
    'js.ctxSelCount': 'Выбрано деталей: {n}',
    'js.ctxMoveToSheet': 'Перенести → Лист {n} ({c} дет.)',
    'js.ctxMoveToNew': 'Перенести → + Новый лист',
    'js.ctxRot90R': 'Повернуть 90° ↷',
    'js.ctxRot90L': 'Повернуть 90° ↶',
    'js.ctxRot15': 'Повернуть ±15° (влево / вправо)',
    'js.ctxRotEach90': 'Каждую деталь на 90° ↷',
    'js.ctxMirror': 'Отразить зеркально',
    'js.ctxReplicatePair': 'Размножить пару',
    'js.ctxCopy': 'Копировать (Ctrl+C)',
    'js.ctxCut': 'Вырезать (Ctrl+X)',
    'js.ctxPaste': 'Вставить (Ctrl+V)',
    'js.ctxFitSel': 'Приблизить к выделенному',
    'js.ctxFindInList': 'Найти в списке деталей',
    'js.ctxSelectAll': 'Выбрать все на листе (Ctrl+A)',
    'js.ctxFitSheet': 'Показать весь лист',
    'js.ctxRotSheet': 'Повернуть лист на 90° ↷',
    'js.ctxAddSheet': 'Добавить новый лист',
    'js.ctxUndo': 'Отменить (Ctrl+Z)',
    'js.ctxSheetTitle': 'Лист {n} · {c} дет.',
    'js.ctxOptSheet': 'Оптимизировать этот лист',
    'js.ctxExpDxf': 'Экспорт DXF…',
    'js.ctxDelSheet': 'Удалить лист',
    'js.delSheetTitle': 'Удаление листа {n}',
    'js.delSheetBody': 'На листе размещено деталей: {c}. Перенести их на Лист {dest} и удалить этот лист?',
    'js.delSheetOk': 'Перенести и удалить',
    'js.delRowTip': 'Удалить',
    'js.opUnassigned': 'Не назн.',
    'js.opCut': 'Рез',
    'js.opEngrave': 'Гравир.',
    'js.opBend': 'Гиб',
    'js.opIgnore': 'Игнор',
    'js.layerElems': '{n} эл.',
    'js.layerSummary': 'Рез: {cut} · Гравировка: {engr} · Гиб: {bend} · Исключено: {ign} · Без назначения: {un}. В DXF раскроя экспортируются только CUT + ENGRAVE.',
    'js.confirmOk': 'Продолжить',
    'js.layerErrFallback': 'Проверьте назначение слоёв.',
    'js.newProjTitle': 'Новый проект',
    'js.newProjBody': 'Очистить список деталей и текущую раскладку?',
    'js.newProjOk': 'Очистить',
    'js.optCfmTitle': 'Оптимизация раскладки',
    'js.optCfmBody': 'Оптимизатор заменит текущую раскладку более компактной, если найдёт лучший вариант. Продолжить?',
    'js.optCfmOk': 'Оптимизировать',
    'js.toolMeasure': 'линейка (длина / Ø)',
    'js.toolMicrojoint': 'микроперемычка (клик по контуру)',
    'js.toolContour': 'контуры (Нар. ↔ Вн.)',
    'js.contourSelSummary': 'Контуров: {n} ({out} нар., {inn} вн.)',
    'js.contourHoverOuter': 'Контур: Наружный (врезка снаружи). Клик / Ctrl / Shift для выбора.',
    'js.contourHoverInner': 'Контур: Внутренний (врезка внутри). Клик / Ctrl / Shift для выбора.',
    'js.ctxSelectContours': 'Выбрать контуры (Нар. ↔ Вн.)…',
    'js.ctxContourOuter': 'Сделать наружным (врезка снаружи)',
    'js.ctxContourInner': 'Сделать внутренним (врезка внутри)',
    'js.ctxContourFlip': 'Поменять Нар. ↔ Вн.',
    'js.ctxContourReset': 'Сбросить на Авто',
    'js.toolLine': 'отрезок',
    'js.toolRect': 'прямоугольник',
    'js.toolCircle': 'окружность',
    'js.toolArc': 'дуга (3 точки)',
    'js.toolText': 'текст',
    'js.toolTrim': 'обрезка до линии',
    'js.toolSplit': 'разрезать деталь по линии',
    'js.toolExtend': 'удлинение до линии',
    'js.modePrefix': 'Режим: {tool} · Esc — выбор',
    'js.arrCircTitle': 'Круговой массив',
    'js.arrRectTitle': 'Прямоугольный массив',
    'js.arrSubGraphic': 'Выбранная графика листа',
    'js.arrSubParts': 'Выбранные детали раскладки',
    'js.arrSubNone': 'Выберите графический объект или детали',
    'js.scalePickPrompt': 'Выберите фигуру графики или деталь на листе для масштабирования.',
    'js.scaleSubGraphic': 'Выбранная графика листа',
    'js.scaleSubPart': 'Выбранная деталь раскладки (с ответвлением)',
    'js.gridHint': 'Шаг сетки: {mult} × {base} мм = {step} мм',
    'js.simOpReady': 'Готов',
    'js.simOpRapid': 'Холостой ход',
    'js.simOpPierce': 'Пробивка',
    'js.simOpEngrave': 'Гравировка',
    'js.simOpLead': 'Врезка',
    'js.simOpCut': 'Резка',
    'js.simNoPath': 'Нет траектории для симуляции. Добавьте детали на лист.',
    'js.machineIdCopied': 'Код компьютера скопирован.',
    'js.licRelTitle': 'Отвязать компьютер',
    'js.licRelBody': 'Освободить лицензию на этом компьютере? Вы сможете активировать её на другом ПК.',
    'js.licRelOk': 'Отвязать',
    'js.costMetal': 'Металл',
    'js.costCut': 'Лазерная резка',
    'js.costPierce': 'Врезки',
    'js.costBend': 'Гибка',
    'js.costMarkup': 'Наценка',
    'js.costTotal': 'ИТОГО ПО СМЕТЕ',
    'js.costMeta': 'Листов: {sh} · Деталей: {p} шт. · Рез: {c} м · Врезки: {pr} · Масса дет./загот.: {m1}/{m2} кг · Остатки (справ.): {rem}',
    'js.costEmpty': 'Добавьте детали или выполните раскладку для расчёта сметы.',
    'js.fnMat': 'Материал',
    'js.fnThk': 'Толщина',
    'js.fnQty': 'Кол-во',
    'js.fnBends': 'Гибы',
    'js.fnBendLen': 'Длина гибов',
    'js.fnNoMatch': 'Ничего не распознано в имени файла'
  };

  function isEn() {
    return curLang === 'en';
  }

  function snapshotDom() {
    if (snapped || typeof document === 'undefined') return;
    snapped = true;
    document._ruTitle = document.title;
    document.querySelectorAll('[data-i18n]').forEach(function (el) {
      el._ruText = el.textContent;
    });
    document.querySelectorAll('[data-i18n-html]').forEach(function (el) {
      el._ruHtml = el.innerHTML;
    });
    document.querySelectorAll('[data-i18n-title]').forEach(function (el) {
      el._ruTitle = el.getAttribute('title') || '';
    });
    document.querySelectorAll('[data-i18n-aria]').forEach(function (el) {
      el._ruAria = el.getAttribute('aria-label') || '';
    });
    document.querySelectorAll('[data-i18n-ph]').forEach(function (el) {
      el._ruPh = el.getAttribute('placeholder') || '';
    });
    document.querySelectorAll('[data-i18n-val]').forEach(function (el) {
      el._ruVal = el.value;
    });
    document.querySelectorAll('[data-i18n-tip]').forEach(function (el) {
      el._ruTip = {
        title: el.dataset.tipTitle || '',
        desc: el.dataset.tipDesc || '',
        key: el.dataset.tipKey || ''
      };
    });
  }

  function localizePalettes() {
    if (typeof document === 'undefined') return;
    var map = isEn() ? PALETTES_EN : PALETTES_RU;
    document.querySelectorAll('.cu-palettes button[data-palette]').forEach(function (b) {
      var p = map[b.dataset.palette];
      if (!p) return;
      b.title = p.note;
      var sw = b.querySelector('i');
      var bg = sw ? sw.style.background : '';
      b.innerHTML = (bg ? '<i style="background:' + bg + '"></i>' : '') + p.name;
    });
  }

  function applyDom() {
    if (typeof document === 'undefined') return;
    snapshotDom();
    var en = isEn();
    document.documentElement.lang = en ? 'en' : 'ru';
    document.title = en ? (EN['app.title'] || document._ruTitle) : document._ruTitle;

    document.querySelectorAll('[data-i18n]').forEach(function (el) {
      var k = el.getAttribute('data-i18n');
      if (en) {
        if (EN[k] !== undefined) el.textContent = EN[k];
      } else if (el._ruText !== undefined) {
        el.textContent = el._ruText;
      }
    });

    document.querySelectorAll('[data-i18n-html]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-html');
      if (en) {
        if (EN[k] !== undefined) el.innerHTML = EN[k];
      } else if (el._ruHtml !== undefined) {
        el.innerHTML = el._ruHtml;
      }
    });

    document.querySelectorAll('[data-i18n-title]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-title');
      if (en) {
        if (EN[k] !== undefined) el.setAttribute('title', EN[k]);
      } else if (el._ruTitle !== undefined) {
        el.setAttribute('title', el._ruTitle);
      }
    });

    document.querySelectorAll('[data-i18n-aria]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-aria');
      if (en) {
        if (EN[k] !== undefined) el.setAttribute('aria-label', EN[k]);
      } else if (el._ruAria !== undefined) {
        el.setAttribute('aria-label', el._ruAria);
      }
    });

    document.querySelectorAll('[data-i18n-ph]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-ph');
      if (en) {
        if (EN[k] !== undefined) el.setAttribute('placeholder', EN[k]);
      } else if (el._ruPh !== undefined) {
        el.setAttribute('placeholder', el._ruPh);
      }
    });

    document.querySelectorAll('[data-i18n-val]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-val');
      if (EN[k] === undefined || el._ruVal === undefined) return;
      if (el.value === el._ruVal || el.value === EN[k]) {
        el.value = en ? EN[k] : el._ruVal;
      }
    });

    document.querySelectorAll('[data-i18n-tip]').forEach(function (el) {
      var k = el.getAttribute('data-i18n-tip');
      if (en) {
        var v = EN[k];
        if (v && typeof v === 'object') {
          if (v.title !== undefined) el.dataset.tipTitle = v.title;
          if (v.desc !== undefined) el.dataset.tipDesc = v.desc;
          if (v.key !== undefined) el.dataset.tipKey = v.key;
        }
      } else if (el._ruTip) {
        el.dataset.tipTitle = el._ruTip.title;
        el.dataset.tipDesc = el._ruTip.desc;
        if (el._ruTip.key) el.dataset.tipKey = el._ruTip.key;
        else delete el.dataset.tipKey;
      }
    });

    localizePalettes();
  }

  function t(key, vars) {
    var dict = isEn() ? EN : RU;
    var s = Object.prototype.hasOwnProperty.call(dict, key) ? dict[key]
      : (Object.prototype.hasOwnProperty.call(RU, key) ? RU[key]
      : (Object.prototype.hasOwnProperty.call(EN, key) ? EN[key] : key));
    if (vars && typeof s === 'string') {
      s = s.replace(/\{([a-zA-Z0-9_]+)\}/g, function (_, k) {
        return vars[k] !== undefined && vars[k] !== null ? String(vars[k]) : '';
      });
    }
    return s;
  }

  var api = {
    lang: curLang,
    isEn: isEn,
    setLang: function (code) {
      var next = (code === 'en') ? 'en' : 'ru';
      var changed = (next !== curLang) || !snapped;
      curLang = next;
      api.lang = curLang;
      if (changed) applyDom();
    },
    applyDom: applyDom,
    t: t,
    localizePalettes: localizePalettes
  };

  if (typeof document !== 'undefined') {
    if (document.readyState !== 'loading') snapshotDom();
    else document.addEventListener('DOMContentLoaded', snapshotDom);
  }

  window.I18N = api;
})();
