import { StrictMode, useEffect, useRef, useState } from 'react';
import { createRoot } from 'react-dom/client';
import PocketBase from 'pocketbase';
import { apiUrlFromPage, publish, runScenario } from '../../shared/scenario.js';

function App() {
  const [steps, setSteps] = useState([]);
  const started = useRef(false);
  useEffect(() => {
    if (started.current) return; // StrictMode runs effects twice in development
    started.current = true;
    runScenario(PocketBase, apiUrlFromPage(), setSteps).then(publish);
  }, []);
  return (
    <main>
      <h1>React {`(${steps.filter((s) => s.ok).length}/${steps.length})`}</h1>
      <ul>
        {steps.map((s) => (
          <li key={s.name}>{s.ok ? 'PASS' : 'FAIL'} {s.name} ({s.detail})</li>
        ))}
      </ul>
    </main>
  );
}

createRoot(document.getElementById('root')).render(<StrictMode><App /></StrictMode>);
