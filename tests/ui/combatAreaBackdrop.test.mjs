// Focused tests for live-area first-person combat overlay projection (#13300).
import test from 'node:test';
import assert from 'node:assert/strict';
import { projectWorld } from '../../src/ui/panels/combatOverlay.js';

test('#13300 projectWorld projects live area-backdrop combat spots accurately across cardinal yaws', () => {
  const aspect = 16 / 9;

  for (const [label, yaw, forward, right] of [
    ['north', 0, [0, 0, -1], [1, 0, 0]],
    ['east', 90, [1, 0, 0], [0, 0, 1]],
    ['south', 180, [0, 0, 1], [-1, 0, 0]],
    ['west', 270, [-1, 0, 0], [0, 0, -1]],
  ]) {
    const cam = [5.5, 1.5, 7.5];
    const fight = {
      presentation: 'first_person',
      firstPersonBackdrop: 'area',
      field: { width: 6, depth: 4 },
      camera: {
        orthographic: false,
        position: cam,
        yaw,
        pitch: 0,
        fov: 70,
      },
    };

    // Directly ahead on the camera centerline -> (0.5, 0.5).
    const center = projectWorld(
      cam[0] + forward[0] * 2,
      cam[1] + forward[1] * 2,
      cam[2] + forward[2] * 2,
      fight,
      aspect,
    );
    assert.ok(center, `${label}: expected center projection`);
    assert.ok(Math.abs(center.u - 0.5) < 1e-6, `${label}: expected u=0.5, got ${center.u}`);
    assert.ok(Math.abs(center.v - 0.5) < 1e-6, `${label}: expected v=0.5, got ${center.v}`);

    // Offset to camera's right -> u > 0.5.
    const toRight = projectWorld(
      cam[0] + forward[0] * 2 + right[0] * 0.5,
      cam[1],
      cam[2] + forward[2] * 2 + right[2] * 0.5,
      fight,
      aspect,
    );
    assert.ok(toRight && toRight.u > 0.5, `${label}: expected right offset u > 0.5, got ${toRight?.u}`);

    // Behind camera -> null.
    const behind = projectWorld(
      cam[0] - forward[0] * 2,
      cam[1],
      cam[2] - forward[2] * 2,
      fight,
      aspect,
    );
    assert.equal(behind, null, `${label}: expected behind-camera point to return null`);
  }
});
