// Keep the same horizon throughout. Its crest starts behind the island and
// settles behind the app icon, independently of language or screen size.
function createOrbit(reduceMotion, saveData) {
  const scene = document.querySelector('.orbit')
  const shade = document.querySelector('.shade')
  const island = document.querySelector('.island-position')
  const mark = document.querySelector('#download img')
  const clamp = v => Math.max(0, Math.min(1, v))
  const smooth = v => v * v * (3 - 2 * v)
  let start, finish, end, target, position, velocity = 0, frame = 0, last = 0

  function paint() {
    const t = position
    const travel = .68 * t + .32 * smooth(t)
    const y = start + (finish - start) * travel
    scene.style.transform = 'translate3d(-50%,calc(' + y + 'px - 64%),0) scale(' + (1 + .105 * travel) + ')'
    // Dim only behind the reading area. The illuminated edge stays visible at the sides.
    const reading = smooth(clamp(t / .21)) * smooth(clamp((1 - t) / .155))
    shade.style.opacity = reading + .08 * t * (1 - reading)
  }

  // Critically damped response to wheel steps. Never take over native scrolling.
  function tick(now) {
    frame = 0
    const dt = Math.max(1, Math.min(now - last, 60))
    last = now
    const rate = .026
    const error = position - target
    const decay = Math.exp(-rate * dt)
    const impulse = (velocity + rate * error) * dt
    velocity = (velocity - rate * impulse) * decay
    position = clamp(target + (error + impulse) * decay)
    if (Math.abs(target - position) < .0001 && Math.abs(velocity) < .000003) {
      position = target
      velocity = 0
    }
    paint()
    if (position !== target) frame = requestAnimationFrame(tick)
  }

  function update(y) {
    target = clamp(y / end)
    if (saveData || reduceMotion.matches || document.hidden) {
      cancelAnimationFrame(frame)
      frame = 0
      velocity = 0
      position = 0
      paint()
      shade.style.opacity = .92 * smooth(clamp(target / .21))
    } else if (!frame && position !== target) {
      last = performance.now()
      frame = requestAnimationFrame(tick)
    }
  }

  function measure() {
    const center = element => element.getBoundingClientRect().top + scrollY + element.offsetHeight / 2
    end = Math.max(1, document.documentElement.scrollHeight - innerHeight)
    start = center(island)
    finish = Math.max(0, Math.min(start, center(mark) - end))
    if (position === undefined) position = clamp(scrollY / end)
    paint()
    update(scrollY)
  }
  measure()
  if (window.ResizeObserver) {
    const observer = new ResizeObserver(measure)
    for (const el of [document.body, island, document.querySelector('#download')]) observer.observe(el)
  }
  window.addEventListener('resize', measure)
  window.addEventListener('pageshow', measure)
  document.addEventListener('visibilitychange', measure)
  reduceMotion.addEventListener('change', measure)
  return {update}
}
