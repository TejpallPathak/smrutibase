/**
 * For a list that is asked for again before its answer is here (another collection, a new search): only the newest
 * question's answer counts. A late one would otherwise fill the list with what nobody asks for any more.
 */
export class Newest {
  private asked = 0;

  /** Call it when asking; what it returns says whether the answer is still wanted. */
  ask(): () => boolean {
    const mine = ++this.asked;
    return () => mine === this.asked;
  }
}
