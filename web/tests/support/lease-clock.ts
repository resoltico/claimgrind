import { vi } from "vitest";

/** Moves the two clocks a display lease reads. Timers and frames keep running in real time. */
export const leaseClock = () => {
  let passed = 0;
  const monotonic = performance.now.bind(performance);
  const wall = Date.now.bind(Date);
  vi.spyOn(performance, "now").mockImplementation(() => monotonic() + passed);
  vi.spyOn(Date, "now").mockImplementation(() => wall() + passed);
  return {
    pass: (milliseconds: number) => {
      passed += milliseconds;
    },
  };
};
