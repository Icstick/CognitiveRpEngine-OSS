export function renderDagTree(svgEl, treeData, { selectedNodeId, onSelectNode, onForkNode }) {
  if (!svgEl || !treeData) return;
  const nodes = treeData.nodes || [];
  const headId = treeData.headNodeId;

  while (svgEl.firstChild) {
    svgEl.removeChild(svgEl.firstChild);
  }

  if (nodes.length === 0) {
    svgEl.setAttribute('height', '80');
    return;
  }

  // Assign deterministic (depth, lane) coordinates
  const byId = new Map(nodes.map(n => [n.nodeId, n]));
  const childrenMap = new Map();
  for (const n of nodes) {
    const pid = n.parentId ?? 0;
    if (!childrenMap.has(pid)) childrenMap.set(pid, []);
    childrenMap.get(pid).push(n);
  }

  let nextLane = 0;
  const layout = new Map();

  function assign(node, depth, lane) {
    layout.set(node.nodeId, { depth, lane, node });
    const kids = childrenMap.get(node.nodeId) || [];
    kids.forEach((kid, idx) => {
      const childLane = idx === 0 ? lane : ++nextLane;
      assign(kid, depth + 1, childLane);
    });
  }

  const roots = nodes.filter(n => !n.parentId || !byId.has(n.parentId));
  roots.forEach((r, idx) => {
    const lane = idx === 0 ? 0 : ++nextLane;
    assign(r, 0, lane);
  });

  const colW = 54;
  const rowH = 44;
  const padX = 28;
  const padY = 26;

  let maxDepth = 0;
  for (const item of layout.values()) {
    if (item.depth > maxDepth) maxDepth = item.depth;
  }

  const width = Math.max(240, padX * 2 + maxDepth * colW + 40);
  const height = Math.max(120, padY * 2 + nextLane * rowH + 30);
  svgEl.setAttribute('width', String(width));
  svgEl.setAttribute('height', String(height));

  const ns = 'http://www.w3.org/2000/svg';

  // Draw edges
  for (const { depth, lane, node } of layout.values()) {
    if (node.parentId && layout.has(node.parentId)) {
      const p = layout.get(node.parentId);
      const x1 = padX + p.depth * colW;
      const y1 = padY + p.lane * rowH;
      const x2 = padX + depth * colW;
      const y2 = padY + lane * rowH;
      const path = document.createElementNS(ns, 'path');
      const cx = (x1 + x2) / 2;
      path.setAttribute('d', `M ${x1} ${y1} C ${cx} ${y1}, ${cx} ${y2}, ${x2} ${y2}`);
      path.setAttribute('fill', 'none');
      path.setAttribute('stroke', 'currentColor');
      path.setAttribute('stroke-opacity', '0.35');
      path.setAttribute('stroke-width', '2');
      svgEl.appendChild(path);
    }
  }

  // Draw nodes
  for (const { depth, lane, node } of layout.values()) {
    const cx = padX + depth * colW;
    const cy = padY + lane * rowH;
    const g = document.createElementNS(ns, 'g');
    g.style.cursor = 'pointer';

    const circle = document.createElementNS(ns, 'circle');
    circle.setAttribute('cx', String(cx));
    circle.setAttribute('cy', String(cy));
    circle.setAttribute('r', node.nodeId === headId ? '10' : '8');
    const isHead = node.nodeId === headId;
    const isSelected = node.nodeId === selectedNodeId;
    circle.setAttribute('fill', isHead ? 'var(--accent)' : (node.speakerId === 'user' ? 'var(--surface)' : 'var(--ok)'));
    circle.setAttribute('stroke', isSelected ? 'var(--danger)' : 'var(--text)');
    circle.setAttribute('stroke-width', isSelected ? '2.5' : '1.5');

    const label = document.createElementNS(ns, 'text');
    label.setAttribute('x', String(cx));
    label.setAttribute('y', String(cy + 20));
    label.setAttribute('text-anchor', 'middle');
    label.setAttribute('font-size', '10');
    label.setAttribute('fill', 'currentColor');
    label.textContent = `#${node.nodeId}`;

    const title = document.createElementNS(ns, 'title');
    title.textContent = `Node #${node.nodeId} (${node.speakerId}): ${node.previewText}`;
    g.appendChild(title);
    g.appendChild(circle);
    g.appendChild(label);

    g.addEventListener('click', () => onSelectNode?.(node));
    g.addEventListener('dblclick', () => onForkNode?.(node));
    svgEl.appendChild(g);
  }
}
