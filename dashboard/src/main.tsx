import { StrictMode } from 'react'
import { createRoot } from 'react-dom/client'
import { App, applyStoredTheme } from './App'
import './index.css'

applyStoredTheme()
createRoot(document.getElementById('root')!).render(
  <StrictMode>
    <App />
  </StrictMode>,
)
