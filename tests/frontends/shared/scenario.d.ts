export interface Step { name: string; ok: boolean; detail: string }
export function runScenario(PocketBase: unknown, apiUrl: string, onProgress?: (steps: Step[]) => void): Promise<Step[]>;
export function apiUrlFromPage(): string;
export function publish(steps: Step[]): void;
