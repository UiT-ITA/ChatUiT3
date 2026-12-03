let passed = false;
let resolveKnown: () => void = () => {};
let resolvePassed: () => void = () => {};

const known = new Promise<void>(resolve => {
  resolveKnown = resolve;
});

const passedPromise = new Promise<void>(resolve => {
  resolvePassed = resolve;
});

/** Resolves once the user's training status says the mandatory training is passed. */
export function whenTrainingPassed(): Promise<void> {
  return passedPromise;
}

/** Resolves once a training status has been set, with whether the mandatory training is passed at that point. */
export async function isTrainingPassedOnceKnown(): Promise<boolean> {
  await known;
  return passed;
}

/** Records a training status: resolves isTrainingPassedOnceKnown, and whenTrainingPassed when the training is passed. */
export function setTrainingPassed(isPassed: boolean): void {
  if (isPassed) {
    passed = true;
    resolvePassed();
  }
  resolveKnown();
}
