import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import './index.css'
import App from './App.tsx'
import AuthGate from './AuthGate'
import EntraAuthGate from './EntraAuthGate'

const isDesktop = '__TAURI_INTERNALS__' in window
const Gate = isDesktop ? EntraAuthGate : AuthGate

createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <Gate>{(user, users, onSaveUsers, identityManaged) =>
      <App currentUser={user} users={users} onSaveUsers={onSaveUsers} identityManaged={identityManaged ?? false} />
    }</Gate>
  </StrictMode>,
)
