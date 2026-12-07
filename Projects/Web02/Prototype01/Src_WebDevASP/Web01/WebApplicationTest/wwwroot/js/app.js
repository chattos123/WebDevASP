// Shared client helpers for the storefront.
const Store = {
  get token() { return localStorage.getItem('token'); },
  get user() { try { return JSON.parse(localStorage.getItem('user')); } catch { return null; } },
  setAuth(data) { localStorage.setItem('token', data.token); localStorage.setItem('user', JSON.stringify(data.user)); },
  logout() { localStorage.removeItem('token'); localStorage.removeItem('user'); location.href = '/index.html'; }
};

async function api(path, options = {}) {
  const headers = { 'Content-Type': 'application/json', ...(options.headers || {}) };
  if (Store.token) headers['Authorization'] = 'Bearer ' + Store.token;
  const res = await fetch('/api' + path, { ...options, headers, body: options.body ? JSON.stringify(options.body) : undefined });
  if (res.status === 401 && Store.token) { Store.logout(); return; }
  let data = null;
  const text = await res.text();
  if (text) { try { data = JSON.parse(text); } catch { data = text; } }
  if (!res.ok) throw new Error((data && data.message) || 'Request failed (' + res.status + ')');
  return data;
}

function esc(s) {
  return String(s ?? '').replace(/[&<>"']/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;', '"': '&quot;', "'": '&#39;' }[c]));
}
const money = n => '₹' + Number(n).toLocaleString('en-IN', { minimumFractionDigits: 0, maximumFractionDigits: 2 });

function showMsg(el, text, ok = false) {
  el.innerHTML = text ? `<div class="msg ${ok ? 'ok' : 'error'}">${esc(text)}</div>` : '';
}

async function cartCount() {
  if (!Store.token) return 0;
  try { const c = await api('/cart'); return c.items.reduce((s, i) => s + i.quantity, 0); } catch { return 0; }
}

async function renderLayout(active) {
  const u = Store.user;
  const count = await cartCount();
  document.getElementById('site-header').innerHTML = `
    <header class="site"><div class="container">
      <a class="brand" href="/index.html">🌿 Nature<span>Cure</span> Store</a>
      <nav class="main">
        <a href="/index.html" class="${active === 'home' ? 'active' : ''}">Home</a>
        <a href="/products.html" class="${active === 'products' ? 'active' : ''}">Shop</a>
        <a href="/learn.html" class="${active === 'learn' ? 'active' : ''}">Learn</a>
        <a href="/cart.html" class="${active === 'cart' ? 'active' : ''}">Cart<span class="badge">${count}</span></a>
        ${u ? `<a href="/orders.html">Orders</a>${u.role === 'Admin' ? '<a href="/admin.html">Admin</a>' : ''}
               <a href="#" onclick="Store.logout();return false;">Logout (${esc(u.fullName)})</a>`
            : `<a href="/login.html">Login</a>`}
      </nav>
    </div></header>`;
  document.getElementById('site-footer').innerHTML = `
    <footer class="site"><div class="container">
      <div>© ${new Date().getFullYear()} NatureCure Store — Naturopathy products inspired by Shri K. V. Dayal's teachings.</div>
      <div class="disclaimer">These statements have not been evaluated by any regulatory authority. Products are not intended to diagnose, treat, cure or prevent any disease. Consult a qualified healthcare professional before use.</div>
    </div></footer>`;
}

async function addToCart(productId, qty = 1) {
  if (!Store.token) { location.href = '/login.html?next=' + encodeURIComponent(location.pathname + location.search); return; }
  try { await api('/cart', { method: 'POST', body: { productId, quantity: qty } }); await renderLayout(document.body.dataset.page); alert('Added to cart'); }
  catch (e) { alert(e.message); }
}
