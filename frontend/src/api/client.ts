export interface UserProfile {
  userId: number;
  staffId: number | null;
  username: string;
  staffNo: string;
  displayName: string;
  staffType: string;
  deptId: number | null;
  deptName: string | null;
  wardId: number | null;
  wardName: string | null;
  roles: string[];
  permissions?: string[];
}

export function hasAnyPermission(user: UserProfile | null, required?: string[]): boolean {
  if (!user) return false;
  if (!required || required.length === 0) return true;
  if (user.roles.includes('ROLE_ADMIN')) return true;
  const perms = user.permissions ?? [];
  if (perms.includes('*')) return true;
  return required.some((p) => perms.includes(p));
}

export interface LoginResponse {
  accessToken: string;
  expiresInSeconds: number;
  user: UserProfile;
}

export interface HealthResponse {
  status: string;
  service: string;
  baseline: string;
  database: string;
  tableCount: number;
  timestamp: string;
}

export interface DepartmentItem {
  id: number;
  code: string;
  name: string;
  deptType: string;
  pinyinCode: string | null;
  isActive: boolean;
}

export interface WardItem {
  id: number;
  code: string;
  name: string;
  deptId: number | null;
  deptName: string | null;
  totalBeds: number;
  vacantBeds: number;
}

export interface ProblemDetails {
  type?: string;
  title?: string;
  status?: number;
  code?: string;
  detail?: string;
  traceId?: string;
}

const TOKEN_KEY = 'newhis_access_token';

export function getStoredToken(): string | null {
  return localStorage.getItem(TOKEN_KEY);
}

export function setStoredToken(token: string | null): void {
  if (token) {
    localStorage.setItem(TOKEN_KEY, token);
  } else {
    localStorage.removeItem(TOKEN_KEY);
  }
}

export async function apiFetch<T>(url: string, init?: RequestInit): Promise<T> {
  const token = getStoredToken();
  const headers = new Headers(init?.headers);
  if (!headers.has('Content-Type') && init?.body) {
    headers.set('Content-Type', 'application/json');
  }
  if (token) {
    headers.set('Authorization', `Bearer ${token}`);
  }

  const res = await fetch(url, { ...init, headers });
  if (!res.ok) {
    let err: ProblemDetails = { title: `HTTP ${res.status}` };
    try {
      err = (await res.json()) as ProblemDetails;
    } catch {
      // ignore non-JSON body
    }
    throw new Error(err.detail || err.title || `请求失败 (${res.status})`);
  }
  return (await res.json()) as T;
}
